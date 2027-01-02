using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BepInEx.Logging;
using LiteNetLib.Utils;
using NightRunnersMP.Shared;

namespace NightRunnersMP;

// rooms, votes, friends, rep and the rest of what a version 7 server has. on an older server Active stays false and none of it shows
internal sealed class Online
{
    public const string Bucket = "stock";
    private const float ListGapSeconds = 3f;
    private const int BoardRows = 10;
    private const int DefaultRoomSize = 16;

    private static readonly (string Command, string Help)[] Commands =
    {
        ("/rooms", "the rooms on this server"),
        ("/room <name>", "make a room, /room private <name> keeps it off the list"),
        ("/join <code>", "join a room by its code, /hub goes back to the HUB"),
        ("/kick <player>", "throw someone out of your room, /ban keeps them out"),
        ("/votekick <player>", "ask the room to vote someone out, /yes and /no vote"),
        ("/block <player>", "hide a player, their chat and their car hitting yours, /unblock undoes it"),
        ("/friend <player>", "ask to be friends, /friends lists them, /unfriend <name> ends it"),
        ("/invite <friend>", "invite a friend into your room, /go joins the last invite you got"),
        ("/ghost <player>", "drive through each other, again turns it off"),
        ("/rep", "your rep, /board shows the top of this server, /prestige trades rep for a prestige"),
        ("/link", "sign this game in to your NRMP account, /unlink signs it out"),
    };

    private readonly ManualLogSource _log;
    private readonly Action<NetDataWriter> _send;
    private readonly Action<string> _say;
    private readonly Func<string, Remote> _find;
    private readonly Func<byte, string> _nameOf;
    private readonly Action<ChatEntry> _line;
    private readonly Action<long> _hide;
    private readonly NetDataWriter _writer = new();
    private readonly HashSet<byte> _ghosting = new();
    private readonly HashSet<byte> _ghostedBy = new();
    private float _listedAt = float.MinValue;
    private bool _printRooms;
    private bool _printFriends;
    private bool _printBoard;
    private uint _voteShown;
    private VoteResult _voteResult;
    private uint _inviteShown;
    private int _incomingShown;
    private (string Host, int Port)? _redirect;

    public bool Active { get; private set; }
    public RoomInfo Room { get; private set; }
    public AccountInfo? Me { get; private set; }
    public List<RoomEntry> Listed { get; private set; } = new();
    public VoteInfo? Vote { get; private set; }
    public RepInfo? Rep { get; private set; }
    public FriendList Friends { get; private set; } = new();
    public List<InviteEntry> Invites { get; private set; } = new();
    public List<BlockEntry> Blocks { get; private set; } = new();
    public List<NamedAccount> Recent { get; private set; } = new();
    public List<BoardEntry> Board { get; private set; }
    public Action<string> Refused;
    // true = something else puts invites in front of the player, no chat line needed
    public Func<bool> InvitesShown;
    public WorldInfo? World { get; private set; }
    public float WorldAt { get; private set; }
    public TrialBoard Trials { get; private set; }
    public readonly Dictionary<int, TrialBoard> TrialBoards = new();
    public event Action<TrialBoard, TrialBoard> TrialsCame;
    public readonly Dictionary<DriftBoard, List<StatEntry>> Drifts = new();
    public readonly Dictionary<StatBoard, List<StatEntry>> Stats = new();
    public readonly Dictionary<byte, byte[]> Places = new();
    public readonly Dictionary<ushort, Dictionary<byte, byte>> Meets = new();
    public Action Changed;
    public Action<byte, int> Pinged;

    public Online(ManualLogSource log, Action<NetDataWriter> send, Action<string> say, Func<string, Remote> find, Func<byte, string> nameOf,
        Action<ChatEntry> line, Action<long> hide)
    {
        _log = log;
        _send = send;
        _say = say;
        _find = find;
        _nameOf = nameOf;
        _line = line;
        _hide = hide;
    }

    public bool InOwnRoom => Room != null && Room.Code.Length > 0;

    // the HUB counts, browsing the list doesn't
    public bool InAnyRoom => Room is { Max: > 0 };

    public bool IRun => InOwnRoom && (Room.Host == Room.You || Me is { Staff: not Staff.None });

    public bool GhostWith(byte slot) => _ghosting.Contains(slot) || _ghostedBy.Contains(slot);

    public void Welcomed(bool rooms)
    {
        Active = rooms;
        _ghosting.Clear();
        _ghostedBy.Clear();
        Places.Clear();
        Meets.Clear();
        Vote = null;
    }

    public void Reset()
    {
        _onListed = null;
        _pc = null;
        _pcSent = false;
        _guestTold = _guestRaced = false;
        GuestReason = "";
        Welcomed(false);
        Room = null;
        Me = null;
        Rep = null;
        World = null;
        Trials = null;
        TrialBoards.Clear();
        Stats.Clear();
        Drifts.Clear();
        Listed = new();
        Friends = new();
        Invites = new();
        Blocks = new();
        Recent = new();
        Board = null;
        _listedAt = float.MinValue;
        _voteShown = 0;
        _inviteShown = 0;
        _incomingShown = 0;
    }

    public bool TakeRedirect(out string host, out int port)
    {
        host = _redirect?.Host;
        port = _redirect?.Port ?? 0;
        var has = _redirect != null;
        _redirect = null;
        return has;
    }

    private void Start(MsgType type)
    {
        _writer.Reset();
        _writer.Put((byte)type);
    }

    private void Ship() => _send(_writer);

    // the menu calls this every frame it shows the rooms
    public void RefreshList(float now, bool force = false)
    {
        if (!Active || !force && now - _listedAt < ListGapSeconds)
            return;
        _listedAt = now;
        Start(MsgType.RoomList);
        _writer.Put(Bucket);
        Ship();
    }

    public void Create(string name, bool isPrivate, int max = DefaultRoomSize, CollisionMode collision = CollisionMode.Dynamic)
    {
        Start(MsgType.RoomCreate);
        new RoomWish
        {
            Name = name, Max = (byte)Math.Clamp(max, 2, Me?.MaxRoomPlayers ?? DefaultRoomSize), Private = isPrivate, Bucket = Bucket,
            Collision = collision,
        }.Write(_writer);
        Ship();
    }

    public void Leave()
    {
        Start(MsgType.RoomLeave);
        Ship();
    }

    public void Kick(byte slot, bool ban) => Deed(ban ? RoomDeed.Ban : RoomDeed.Kick, slot, "");

    public void Set(RoomField field, byte value)
    {
        Start(MsgType.RoomSet);
        _writer.Put((byte)field);
        _writer.Put(value);
        Ship();
    }

    public void VoteOn(VoteAction action, byte slot, string reason) => StartVote(action, slot, reason);

    public void BlockAccount(string account, byte flags, byte slot = Protocol.NoSlot) => SetBlock(slot, account, flags);

    public void FriendDo(FriendAction action, string account, byte slot = Protocol.NoSlot) => Friend(action, account, slot);

    public void AnswerInvite(uint id, bool accept) => Friend(accept ? FriendAction.AcceptInvite : FriendAction.DeclineInvite, "", Protocol.NoSlot, id);

    public void WantBoard()
    {
        Start(MsgType.LeaderboardWant);
        Ship();
    }

    private Task<bool> _onListed;
    private bool _guestTold;

    public string GuestReason = "";

    private bool _guestRaced;

    private bool Unlinked => Active && Me is { Guest: true } && !Account.SignedIn && !Account.Linking;

    // the server doesn't say if it's on the website's list, its races only count there when it is
    public void TickGuest(string host, int port)
    {
        if (_guestTold || !Unlinked)
            return;
        _onListed ??= ServerBrowser.Listed(host, port);
        if (!_onListed.IsCompleted)
            return;
        _guestTold = true;
        if (_onListed.IsCompletedSuccessfully && _onListed.Result)
            _say("You're a guest, so races don't count on the website. Type /link to sign in");
    }

    private Task<byte[]> _pc;
    private bool _pcSent;

    public void TickPc(string host, int port)
    {
        _pc ??= PcCode.For(host, port);
        if (_pcSent || !Active || !_pc.IsCompleted)
            return;
        _pcSent = true;
        if (!_pc.IsCompletedSuccessfully || _pc.Result == null)
            return;
        Start(MsgType.PcCode);
        _writer.Put(_pc.Result);
        Ship();
    }

    public void GameRace(GameRaceStage stage, byte slot, int route, int wager, byte winner)
    {
        if (stage == GameRaceStage.Ended && !_guestRaced && Unlinked && _onListed is { IsCompletedSuccessfully: true, Result: true })
        {
            _guestRaced = true;
            _say("That race didn't count on the website, you're a guest. Type /link to sign in");
        }
        Start(MsgType.GameRace);
        _writer.Put((byte)stage);
        _writer.Put(slot);
        _writer.Put(route);
        _writer.Put(wager);
        _writer.Put(winner);
        _writer.Put(0);
#if GAME_ONLINE
        _writer.Put(RaceRank.Unranked(slot));
#endif
        Ship();
    }

    public void Report(ReportKind kind, byte slot, long line, string subject, string reason)
    {
        Start(MsgType.ReportEx);
        _writer.Put((byte)kind);
        _writer.Put(slot);
        _writer.Put(line);
        _writer.Put(subject ?? "");
        _writer.Put(reason ?? "");
        Ship();
    }

    // "" is the HUB
    public void Join(string code)
    {
        Start(MsgType.RoomJoin);
        _writer.Put(BareCode(code));
        Ship();
    }

    public static string BareCode(string code) => string.Concat((code ?? "").Where(c => c < 128 && char.IsLetterOrDigit(c))).ToUpperInvariant();

    public void SignIn(string ticket)
    {
        Start(MsgType.SignIn);
        _writer.Put(ticket);
        Ship();
    }

    public void CastVote(bool yes)
    {
        if (Vote is not { Result: VoteResult.Open } vote)
        {
            _say("No vote is running");
            return;
        }
        Start(MsgType.VoteCast);
        _writer.Put(vote.Id);
        _writer.Put(yes);
        Ship();
    }

    public void WantStats(StatBoard kind)
    {
        if (!Active)
            return;
        Start(MsgType.StatsWant);
        _writer.Put((byte)kind);
        Ship();
    }

    public void WantDrifts(DriftBoard list) => Drift(list, 0);

    public void SendDrift(DriftBoard list, int score)
    {
        if (Drifts.Count > 0 && !(Drifts.TryGetValue(list, out var drifts) && drifts.Exists(d => d.Account == Me?.Id && d.Value >= score)))
            Drift(list, score);
    }

    private void Drift(DriftBoard list, int score)
    {
        if (!Active)
            return;
        Start(MsgType.Drift);
        _writer.Put((byte)list);
        _writer.Put(score);
        Ship();
    }

    public void SendTrial(int route, int ms)
    {
        if (!Active)
            return;
        Start(MsgType.TrialTime);
        _writer.Put(route);
        _writer.Put(ms);
        Ship();
    }

    private void Deed(RoomDeed deed, byte slot, string reason)
    {
        Start(MsgType.RoomAction);
        _writer.Put((byte)deed);
        _writer.Put(slot);
        _writer.Put(reason);
        Ship();
    }

    private void StartVote(VoteAction action, byte slot, string reason)
    {
        Start(MsgType.VoteStart);
        _writer.Put((byte)action);
        _writer.Put(slot);
        _writer.Put(reason);
        Ship();
    }

    private void SetBlock(byte slot, string account, byte flags)
    {
        Start(MsgType.SetBlock);
        _writer.Put(slot);
        _writer.Put(account);
        _writer.Put(flags);
        Ship();
    }

    private void Friend(FriendAction action, string account = "", byte slot = Protocol.NoSlot, uint invite = 0)
    {
        Start(MsgType.FriendCommand);
        _writer.Put((byte)action);
        _writer.Put(account);
        _writer.Put(slot);
        _writer.Put(invite);
        Ship();
    }

    private void Ghost(byte slot, bool on)
    {
        Start(MsgType.CollisionGhost);
        _writer.Put(slot);
        _writer.Put(on);
        Ship();
    }

    // true = it was one of mine
    public bool Command(string text)
    {
        var space = text.IndexOf(' ');
        var command = (space < 0 ? text : text.Substring(0, space)).ToLowerInvariant();
        var rest = space < 0 ? "" : text.Substring(space + 1).Trim();
        switch (command)
        {
            case "/link":
                Account.Link(_say);
                return true;
            case "/unlink":
                Account.Forget(_say);
                return true;
            case "/prestige":
                Account.Prestige(_say);
                return true;
            case "/name":
                Account.Name(rest, _say);
                return true;
        }
        if (!Active)
            return false;
        switch (command)
        {
            case "/help":
                foreach (var (usage, help) in Commands)
                    _say($"{usage}  {help}");
                return true;
            case "/rooms":
                _printRooms = true;
                RefreshList(0f, true);
                return true;
            case "/room":
                var isPrivate = rest.StartsWith("private ", StringComparison.OrdinalIgnoreCase);
                var name = isPrivate ? rest.Substring(8).Trim() : rest;
                if (name.Length == 0)
                    _say("/room <name>, or /room private <name>");
                else
                    Create(name, isPrivate);
                return true;
            case "/join":
                if (rest.Length == 0)
                    _say("/join <code>, the code is in /rooms or from whoever made the room");
                else
                    Join(rest);
                return true;
            case "/hub":
            case "/road":
                Join("");
                return true;
            case "/kick":
            case "/ban":
                if (Target(rest, out var thrown, out var why))
                    Deed(command == "/ban" ? RoomDeed.Ban : RoomDeed.Kick, thrown.Id, why);
                return true;
            case "/votekick":
            case "/voteban":
                if (Target(rest, out var voted, out var reason))
                    StartVote(command == "/voteban" ? VoteAction.Ban : VoteAction.Kick, voted.Id, reason);
                return true;
            case "/yes":
            case "/no":
                CastVote(command == "/yes");
                return true;
            case "/block":
                if (Target(rest, out var blocked, out _))
                    SetBlock(blocked.Id, "", Block.Name | Block.Collision | Block.Player | Block.Chat | Block.Livery);
                return true;
            case "/unblock":
                var entry = Blocks.FirstOrDefault(b => b.Name.Equals(rest, StringComparison.OrdinalIgnoreCase));
                if (entry.Account == null)
                    _say(Blocks.Count == 0 ? "You have nobody blocked" : $"Blocked: {string.Join(", ", Blocks.Select(b => b.Name))}");
                else
                    SetBlock(Protocol.NoSlot, entry.Account, 0);
                return true;
            case "/friend":
                var asked = Friends.Incoming.FirstOrDefault(a => a.Name.Equals(rest, StringComparison.OrdinalIgnoreCase));
                if (asked.Account != null)
                    Friend(FriendAction.Accept, asked.Account);
                else if (Target(rest, out var liked, out _))
                    Friend(FriendAction.Request, "", liked.Id);
                return true;
            case "/unfriend":
                var friend = Friends.Friends.FirstOrDefault(f => f.Name.Equals(rest, StringComparison.OrdinalIgnoreCase));
                var waiting = Friends.Outgoing.FirstOrDefault(a => a.Name.Equals(rest, StringComparison.OrdinalIgnoreCase));
                var asking = Friends.Incoming.FirstOrDefault(a => a.Name.Equals(rest, StringComparison.OrdinalIgnoreCase));
                if (friend.Account != null)
                    Friend(FriendAction.Remove, friend.Account);
                else if (waiting.Account != null)
                    Friend(FriendAction.Cancel, waiting.Account);
                else if (asking.Account != null)
                    Friend(FriendAction.Decline, asking.Account);
                else
                    _say($"No friend called {rest}");
                return true;
            case "/friends":
                PrintFriends();
                return true;
            case "/invite":
                var invited = Friends.Friends.FirstOrDefault(f => f.Name.Equals(rest, StringComparison.OrdinalIgnoreCase));
                if (invited.Account == null)
                    _say($"No friend called {rest}");
                else if (!InOwnRoom)
                    _say("Make or join a room first, the HUB needs no invite");
                else
                    Friend(FriendAction.Invite, invited.Account);
                return true;
            case "/go":
                if (Invites.Count == 0)
                    _say("Nobody invited you");
                else
                    Friend(FriendAction.AcceptInvite, "", Protocol.NoSlot, Invites[Invites.Count - 1].Id);
                return true;
            case "/ghost":
                if (!Target(rest, out var through, out _))
                    return true;
                var on = _ghosting.Add(through.Id);
                if (!on)
                    _ghosting.Remove(through.Id);
                Ghost(through.Id, on);
                _say(on ? $"You and {through.Name} drive through each other now" : $"You and {through.Name} can hit each other again");
                return true;
            case "/rep":
                _say(Rep is { } rep
                    ? $"{rep.Rep} rep, prestige {rep.Prestige}, bets up to {rep.BetLimit}{(rep.Ranked ? "" : ". This server isn't ranked, races here don't count on the website")}"
                    : "No rep yet");
                return true;
            case "/board":
                _printBoard = true;
                WantBoard();
                return true;
        }
        return false;
    }

    private bool Target(string text, out Remote remote, out string reason)
    {
        reason = "";
        remote = _find(text);
        // a name can have spaces in it, so the longest start of the text that is one wins
        for (var cut = text.LastIndexOf(' '); remote == null && cut > 0; cut = text.LastIndexOf(' ', cut - 1))
        {
            remote = _find(text.Substring(0, cut));
            reason = text.Substring(cut + 1).Trim();
        }
        if (remote == null)
            _say(text.Length == 0 ? "Who? Type their name after the command" : $"Nobody here is called {text}");
        return remote != null;
    }

    private void PrintFriends()
    {
        if (Friends.Friends.Count + Friends.Incoming.Count + Friends.Outgoing.Count == 0)
        {
            _say("No friends yet, /friend <player> asks someone in your room");
            return;
        }
        foreach (var friend in Friends.Friends.OrderByDescending(f => f.Online))
            _say(!friend.Online ? $"{friend.Name}  offline"
                : friend.RoomName.Length == 0 ? $"{friend.Name}  online"
                : $"{friend.Name}  in {friend.RoomName} {friend.Players}/{friend.Max}{(friend.Private ? "" : $", /join {friend.RoomCode}")}");
        foreach (var asked in Friends.Incoming)
            _say($"{asked.Name} wants to be friends, /friend {asked.Name} accepts");
        foreach (var asked in Friends.Outgoing)
            _say($"{asked.Name} hasn't answered yet");
    }

    // false = not one of mine
    public bool Receive(MsgType type, NetDataReader reader, float now)
    {
        switch (type)
        {
            case MsgType.Account:
                Me = AccountInfo.Read(reader);
                // only a server with rooms sends this, and it comes before the first room does
                Active = true;
                Changed?.Invoke();
                if (Me.Value.Guest && Account.TicketProblem.Length > 0)
                {
                    _guestTold = true;
                    GuestReason = $"You're on as a guest, races here won't count. {Account.TicketProblem}";
                    _say(GuestReason);
                }
                else if (Me.Value.Guest && Account.SignedIn)
                    _say("This server couldn't check your account, you're on as a guest. Races here won't count");
                if (!string.IsNullOrEmpty(Me.Value.Restriction))
                    _say(SafeText.Clean(Me.Value.Restriction, Protocol.MaxChatLength));
                return true;
            case MsgType.RoomState:
                var before = Room?.Code;
                Room = RoomInfo.Read(reader);
                if (before != Room.Code && Room.Max > 0)
                    _say(Room.Code.Length == 0 ? "You're in the HUB"
                        : $"You're in {Clean(Room.Name)}, code {Room.Code}{(Room.Private ? ", only people with the code get in" : "")}");
                if (before != Room.Code && Room.Max > 0)
                {
                    Drifts.Remove(DriftBoard.EbisuRoom);
                    WantDrifts(DriftBoard.HarunaRoom);
                }
                Changed?.Invoke();
                return true;
            case MsgType.Rooms:
                Listed = RoomEntry.ReadList(reader);
                if (_printRooms)
                {
                    _printRooms = false;
                    foreach (var room in Listed)
                        _say($"{(room.Code.Length == 0 ? "/hub" : $"/join {room.Code}")}  {Clean(room.Name)}  {room.Players}/{room.Max}{(room.Friends > 0 ? $", {room.Friends} friends" : "")}");
                }
                return true;
            case MsgType.RoomRefused:
                var refusal = (RoomRefusal)reader.GetByte();
                var detail = Clean(reader.GetString());
                var refused = refusal switch
                {
                    RoomRefusal.NoSuchRoom => "No room has that code",
                    RoomRefusal.Full => "That room is full",
                    RoomRefusal.Banned => "You're banned from that room",
                    RoomRefusal.Kicked => "You were kicked from that room, give it a few minutes",
                    RoomRefusal.VotedOut => "The room voted you out, give it a few minutes",
                    RoomRefusal.VoteBanned => "The room voted to keep you out",
                    RoomRefusal.Closed => "That room closed",
                    RoomRefusal.NotAllowed => "Only whoever runs the room can do that",
                    RoomRefusal.TooMany => "Too many rooms right now, try again in a minute",
                    RoomRefusal.Idle => "You sat still too long and were moved out of the room",
                    _ => "The server said no",
                } + (detail.Length > 0 ? $": {detail}" : "");
                _say(refused);
                Refused?.Invoke(refused);
                return true;
            case MsgType.Redirect:
                _redirect = (reader.GetString(), reader.GetUShort());
                return true;
            case MsgType.ChatLine:
                var lines = ChatEntry.ReadAll(reader);
                // more than one is what was said before i came in, the tail of it is enough
                foreach (var line in lines.Skip(Math.Max(0, lines.Count - Protocol.HistoryShown)))
                    _line(line);
                return true;
            case MsgType.ChatHidden:
                _hide(reader.GetLong());
                return true;
            case MsgType.VoteState:
                ShowVote(VoteInfo.Read(reader));
                return true;
            case MsgType.Blocks:
                Blocks = BlockEntry.ReadList(reader, out _);
                return true;
            case MsgType.Friends:
                Friends = FriendList.Read(reader);
                if (Friends.Incoming.Count > _incomingShown)
                    _say($"{Clean(Friends.Incoming[Friends.Incoming.Count - 1].Name)} wants to be friends, /friends shows who");
                _incomingShown = Friends.Incoming.Count;
                if (_printFriends)
                    PrintFriends();
                _printFriends = false;
                return true;
            case MsgType.Invites:
                Invites = InviteEntry.ReadList(reader);
                if (Invites.Count > 0 && Invites[Invites.Count - 1].Id != _inviteShown)
                {
                    var invite = Invites[Invites.Count - 1];
                    _inviteShown = invite.Id;
                    if (InvitesShown?.Invoke() != true)
                        _say($"{Clean(invite.Name)} invited you to {Clean(invite.RoomName)}, /go takes you there");
                }
                return true;
            case MsgType.RecentPlayers:
                Recent = NamedAccount.ReadList(reader);
                return true;
            case MsgType.LiveryStatus:
                var note = LiveryNote.Read(reader);
                if (note.Verdict != LiveryVerdict.Ok)
                    _say($"Your livery was {(note.Verdict == LiveryVerdict.Removed ? "taken down" : "refused")} by this server{(string.IsNullOrEmpty(note.Reason) ? "" : $": {Clean(note.Reason)}")}");
                return true;
            case MsgType.LiveryRemoved:
                return true;
            case MsgType.Rep:
                var rep = RepInfo.Read(reader);
                if (rep.Change != 0)
                    _say($"{(rep.Change > 0 ? "+" : "")}{rep.Change} rep, {rep.Rep} now");
                Rep = rep;
                return true;
            case MsgType.Leaderboard:
                var board = BoardEntry.ReadList(reader);
                Board = board;
                if (!_printBoard)
                    return true;
                _printBoard = false;
                if (board.Count == 0)
                    _say("Nobody has raced for rep here yet");
                foreach (var row in board.Take(BoardRows))
                    _say($"{row.Rank}. {Clean(row.Name)}  {row.Rep} rep{(row.Prestige > 0 ? $", prestige {row.Prestige}" : "")}  {row.Wins}-{row.Losses}");
                var mine = board.Skip(BoardRows).LastOrDefault();
                if (mine.Name != null && Me != null && mine.Account == Me.Value.Id)
                    _say($"{mine.Rank}. you  {mine.Rep} rep  {mine.Wins}-{mine.Losses}");
                return true;
            case MsgType.Trials:
                Trials = TrialBoard.Read(reader);
                TrialBoards.TryGetValue(Trials.Route, out var earlier);
                TrialBoards[Trials.Route] = Trials;
                TrialsCame?.Invoke(earlier, Trials);
                return true;
            case MsgType.Stats:
                var kind = (StatBoard)reader.GetByte();
                var stats = new List<StatEntry>();
                for (var n = reader.GetByte(); n > 0; n--)
                    stats.Add(StatEntry.Read(reader));
                Stats[kind] = stats;
                return true;
            case MsgType.Drift:
                var drifts = Drifts[(DriftBoard)reader.GetByte()] = new List<StatEntry>();
                for (var n = reader.GetByte(); n > 0; n--)
                    drifts.Add(StatEntry.Read(reader));
                return true;
            case MsgType.RaceInvite:
                ShowSeries(SeriesInfo.Read(reader));
                return true;
            case MsgType.WorldState:
                World = WorldInfo.Read(reader);
                WorldAt = now;
                return true;
            case MsgType.PlayerPlace:
                Places[reader.GetByte()] = reader.GetRemainingBytes();
                return true;
            case MsgType.CollisionGhost:
                var slot = reader.GetByte();
                if (reader.GetBool() ? _ghostedBy.Add(slot) : _ghostedBy.Remove(slot))
                    _say(_ghostedBy.Contains(slot) ? $"{_nameOf(slot)} and you drive through each other now" : $"{_nameOf(slot)} and you can hit each other again");
                return true;
            case MsgType.MeetspotRoom:
                var bays = Meets[reader.GetUShort()] = new Dictionary<byte, byte>();
                for (var n = reader.GetByte(); n > 0; n--)
                    bays[reader.GetByte()] = reader.GetByte();
                return true;
            case MsgType.RoomPings:
                for (var n = reader.GetByte(); n > 0; n--)
                    Pinged?.Invoke(reader.GetByte(), reader.GetUShort());
                return true;
            case MsgType.MeetspotReply:
            case MsgType.PropState:
            case MsgType.PropTable:
            case MsgType.TrafficHandoff:
                return true;
        }
        return false;
    }

    // on 3.4.6 the game's own phone and room feed show the vote
    public Func<VoteInfo, bool> GameVote;

    private void ShowVote(VoteInfo vote)
    {
        if (GameVote?.Invoke(vote) == true)
        {
            Vote = vote;
            return;
        }
        var what = vote.Action == VoteAction.Ban ? "keep out" : "kick";
        var who = Clean(vote.TargetName);
        if (vote.Id != _voteShown)
        {
            _voteShown = vote.Id;
            _voteResult = VoteResult.Open;
            if (vote.Result == VoteResult.Open)
                _say($"{_nameOf(vote.Starter)} started a vote to {what} {who}{(string.IsNullOrEmpty(vote.Reason) ? "" : $" ({Clean(vote.Reason)})")}. "
                    + (vote.CanVote ? $"/yes or /no, {vote.EndsInMs / 1000} s, {vote.Needed} needed" : "You can't vote on this one"));
        }
        if (vote.Result != _voteResult)
        {
            _voteResult = vote.Result;
            _say(vote.Result == VoteResult.Passed ? $"The vote to {what} {who} passed, {vote.Yes} to {vote.No}" : $"The vote to {what} {who} failed, {vote.Yes} to {vote.No}");
        }
        Vote = vote;
    }

    private void ShowSeries(SeriesInfo series)
    {
        var rival = _nameOf(series.Rival);
        _say(series.Kind switch
        {
            SeriesKind.Invite => $"{rival} wants a best of {series.Rounds} with you",
            SeriesKind.Round => $"Round {series.Round} of {series.Rounds} against {rival}, {series.Mine} to {series.Theirs}",
            SeriesKind.Result => series.Mine > series.Theirs ? $"You took the series against {rival}, {series.Mine} to {series.Theirs}" : $"{rival} took the series, {series.Theirs} to {series.Mine}",
            _ => $"The series with {rival} is off",
        });
    }

    private static string Clean(string text) => SafeText.Clean(text ?? "", Protocol.MaxChatLength);
}
