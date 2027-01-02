#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Runtime;
using NightRunnersMP.Shared;
using PlanetJem.Core;
using PlanetJem.Multiplayer;
using PlanetJem.UI.Pause;
using UnityEngine;
using Il2CppList = Il2CppSystem.Collections.Generic;

namespace NightRunnersMP;

// the game's own ONLINE page runs as it is. what it asks the game's online system gets NRMP's rooms, players, friends and rank as the answer,
// what it tells it to do goes to the NRMP server
internal static class GamePage
{
    private const float JoinSeconds = 8f;
    private const int FallbackRoomSize = 16;
    private const int MinVoters = 3;

    private static ManualLogSource _log;
    private static NetGlobalRep _rep;
    private static NetLeaderboard _board;
    private static RepInfo? _repSeen;
    private static object _roomsSeen;
    private static object _friendsSeen;
    private static object _blocksSeen;
    private static object _recentSeen;
    private static object _boardSeen;
    private static object _invitesSeen;
    private static Il2CppList.List<NetInvite> _invites;
    private static float _joiningUntil;
    private static string _refusal;
    private static bool _wired;

    private static OnlineScreen.Host Host => OnlineScreen.Hooks;
    private static Online Rooms => Host.Rooms;

    public static bool Live => Plugin.NativePage.Value && Host != null && Host.IsWelcomed();

    public static bool InRoom => Live && Rooms.InAnyRoom;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        var net = typeof(NetSystem);
        var me = typeof(GamePage);
        foreach (var name in new[] { nameof(SignInSource), nameof(RoomAccountOf), nameof(RoomPlayerIdOf), nameof(AccountOfPlayer), nameof(CanManage), nameof(CanStartVote), nameof(KickFromRoom), nameof(BanFromRoom),
            nameof(HandOverRoom), nameof(StartVote), nameof(SetRoomPrivate), nameof(SetRoomCollisions), nameof(SendBlock), nameof(AcceptFriend), nameof(DeclineFriend), nameof(CancelFriendRequest),
            nameof(RemoveFriend), nameof(SendFriendRequest), nameof(InviteToRoom), nameof(Report), nameof(ReportChatLine), nameof(ReportLivery), nameof(ReportRoomName), nameof(ReportLeaderboardName),
            nameof(ResetGlobalRep), nameof(AskRewardCall), nameof(RefreshLeaderboard), nameof(RefreshRecentPlayers), nameof(RefreshFriends), nameof(RefreshGlobalRep), nameof(SearchRooms),
            nameof(JoinOnline), nameof(HostOnline), nameof(TryGetPingToHost), nameof(AcceptInvite), nameof(DeclineInvite) })
            harmony.Patch(AccessTools.Method(net, name), new HarmonyMethod(me, name));
        harmony.Patch(AccessTools.Method(net, nameof(NetSystem.Leave), Type.EmptyTypes), new HarmonyMethod(me, nameof(Leave)));
        foreach (var name in new[] { nameof(Status), nameof(IsOnline), nameof(NeedsSignIn), nameof(TermsPending), nameof(CanUseFriends), nameof(GlobalRep), nameof(Leaderboard), nameof(OnlineCode),
            nameof(RoomName), nameof(RoomTitle), nameof(RoomTitleCode), nameof(IsRoomPrivate), nameof(IsRoomClassicCollisions), nameof(CanReport), nameof(RoomSizeLimit) })
            harmony.Patch(AccessTools.PropertyGetter(net, name), new HarmonyMethod(me, name));
        var page = typeof(PauseOnlinePage);
        harmony.Patch(AccessTools.Method(page, "CanInvite"), new HarmonyMethod(me, nameof(CanInvite)));
        harmony.Patch(AccessTools.Method(typeof(PlanetJem.UI.PauseMap.PauseMapLcd), "UpdatePlayers"), new HarmonyMethod(me, nameof(CountRoom)), new HarmonyMethod(me, nameof(Counted)));
        harmony.Patch(AccessTools.Method(page, "CleanCode"), new HarmonyMethod(me, nameof(CleanCode)));
        foreach (var name in new[] { "JoinFailedText", "JoinRefusedText" })
        {
            foreach (var method in AccessTools.GetDeclaredMethods(page).Where(m => m.Name == name))
                harmony.Patch(method, new HarmonyMethod(me, nameof(JoinText)));
        }
    }

    // the head count on the pause screen is the whole room too
    private static void CountRoom() => ModSession.ForPage = Live;

    private static void Counted() => ModSession.ForPage = false;

    // nothing of the game's own account lists is ever read or polled while the mod is loaded
    private static bool SignInSource(ref string __result)
    {
        __result = null;
        return false;
    }

    public static void Tick()
    {
        ModSession.ForPage = false;
        if (Host == null)
            return;
        if (!_wired)
        {
            _wired = true;
            Rooms.Refused += text =>
            {
                _refusal = text;
                _joiningUntil = 0f;
            };
            Rooms.InvitesShown = () => Live;
        }
        if (!Live)
        {
            _roomsSeen = _friendsSeen = _blocksSeen = _recentSeen = _boardSeen = _invitesSeen = null;
            _repSeen = null;
            return;
        }
        var net = GameMaster.Exists ? GameMaster.Net : null;
        if (net == null)
            return;
        try
        {
            net.Availability = NetAvailability.Available;
            if (Rooms.InAnyRoom)
            {
                _joiningUntil = 0f;
                net.roomSize_ = Rooms.Room.Max;
            }
            if (!ReferenceEquals(_roomsSeen, Rooms.Listed))
                FillRooms(net);
            if (!ReferenceEquals(_friendsSeen, Rooms.Friends))
                FillFriends(net);
            if (!ReferenceEquals(_blocksSeen, Rooms.Blocks))
                FillBlocks(net);
            if (!ReferenceEquals(_recentSeen, Rooms.Recent))
                FillRecent(net);
            if (!ReferenceEquals(_boardSeen, Rooms.Board))
                FillBoard(net);
            if (!Nullable.Equals(_repSeen, Rooms.Rep))
                FillRep(net);
            if (!ReferenceEquals(_invitesSeen, Rooms.Invites))
                FillInvites(net);
        }
        catch (Exception e)
        {
            _log.LogError($"Game page: {e}");
        }
    }

    private static void FillRooms(NetSystem net)
    {
        var rooms = Rooms.Listed;
        _roomsSeen = rooms;
        Raw.Fill(net.rooms_, new NetRoom("", "", 0, 0, 0), rooms.Count, 0x20, (i, at) =>
        {
            Raw.Text(at, rooms[i].Code);
            Raw.Text(at + 0x8, rooms[i].Code.Length == 0 ? "HUB" : rooms[i].Name);
            Raw.Int(at + 0x10, rooms[i].Players);
            Raw.Int(at + 0x14, rooms[i].Max);
            Raw.Int(at + 0x18, rooms[i].Friends);
        });
        net.IsSearchingRooms = false;
        net.RoomsVersion++;
        _log.LogInfo($"Game page: {rooms.Count} rooms listed");
    }

    private static void FillFriends(NetSystem net)
    {
        var all = Rooms.Friends;
        _friendsSeen = all;
        // the game only offers to join a friend whose room is on its own build
        var bucket = NetSystem.LobbyBucket();
        Raw.Fill(net.friends_, new NetFriend("", "", false, "", "", "", 0, 0), all.Friends.Count, 0x40, (i, at) =>
        {
            var friend = all.Friends[i];
            Raw.Text(at, friend.Account);
            Raw.Text(at + 0x8, friend.Name);
            Raw.Bool(at + 0x10, friend.Online);
            // no code at all reads as online in no room. the HUB's code is empty, its name isn't
            if (friend.RoomName.Length > 0)
                Raw.Text(at + 0x18, friend.RoomCode);
            Raw.Text(at + 0x20, friend.RoomName.Length > 0 && friend.RoomCode.Length == 0 ? "HUB" : friend.RoomName);
            Raw.Text(at + 0x28, bucket);
            Raw.Int(at + 0x30, friend.Players);
            Raw.Int(at + 0x34, friend.Max);
            Raw.Bool(at + 0x38, friend.Private);
        });
        Raw.Fill(net.incoming_, new NetFriendRequest("", "", ""), all.Incoming.Count, 0x20, (i, at) => Request(at, all.Incoming[i]));
        Raw.Fill(net.outgoing_, new NetFriendRequest("", "", ""), all.Outgoing.Count, 0x20, (i, at) => Request(at, all.Outgoing[i]));
        net.FriendsError = null;
        net.FriendsVersion++;
        _log.LogInfo($"Game page: {all.Friends.Count} friends, {all.Incoming.Count} asking, {all.Outgoing.Count} asked{(all.Friends.Count > 0 ? ": " + string.Join(", ", all.Friends.Select(Where)) : "")}");
    }

    private static string Where(FriendEntry friend) =>
        !friend.Online ? $"{friend.Name} offline" : friend.RoomName.Length == 0 ? $"{friend.Name} in no room" : $"{friend.Name} in {friend.RoomName} [{friend.RoomCode}] {friend.Players}/{friend.Max}{(friend.Private ? " private" : "")}";

    // what the game's own list holds right now, for the debug
    public static string Friends()
    {
        var net = GameMaster.Net;
        var list = net.friends_;
        var data = Raw.Data(list);
        var rows = new List<string>();
        for (var i = 0; i < list.Count; i++)
        {
            var at = data + i * 0x40;
            rows.Add($"{Raw.Read(at + 0x8)} online {Raw.Flag(at + 0x10)} room \"{Raw.Read(at + 0x20)}\" [{Raw.Read(at + 0x18)}] bucket {Raw.Read(at + 0x28)} {Raw.Number(at + 0x30)}/{Raw.Number(at + 0x34)}");
        }
        return $"game list version {net.FriendsVersion}: {string.Join("; ", rows)} || server: {string.Join(", ", Rooms.Friends.Friends.Select(Where))} || lobby bucket {NetSystem.LobbyBucket()}, invites {Rooms.Invites.Count}";
    }

    public static string AnswerInvite(bool accept)
    {
        if (Rooms.Invites.Count == 0)
            return "no invite";
        var key = "invite:" + Rooms.Invites[Rooms.Invites.Count - 1].Id;
        var net = GameMaster.Net;
        if (accept)
            net.AcceptInvite(key);
        else
            net.DeclineInvite(key);
        return (accept ? "accepted " : "declined ") + key;
    }

    private static void Request(IntPtr at, NamedAccount who)
    {
        Raw.Text(at, who.Account);
        Raw.Text(at + 0x8, who.Name);
        Raw.Text(at + 0x10, "");
    }

    private static void FillBlocks(NetSystem net)
    {
        var blocks = Rooms.Blocks;
        _blocksSeen = blocks;
        net.blocks_.Clear();
        net.blockNames_.Clear();
        net.blockOrder_.Clear();
        foreach (var block in blocks)
        {
            net.blocks_[block.Account] = block.Flags;
            net.blockNames_[block.Account] = block.Name ?? "";
            net.blockOrder_.Add(block.Account);
        }
        var shown = blocks.Where(b => (b.Flags & Block.Player) != 0).ToList();
        Raw.Fill(net.blocked_, new NetBlock("", "", 0), shown.Count, 0x18, (i, at) =>
        {
            Raw.Text(at, shown[i].Account);
            Raw.Text(at + 0x8, shown[i].Name);
            Raw.Int(at + 0x10, shown[i].Flags);
        });
        net.blocksLoaded_ = true;
        net.BlocksVersion++;
        _log.LogInfo($"Game page: {blocks.Count} players with a setting, {shown.Count} blocked");
    }

    private static void FillRecent(NetSystem net)
    {
        var recent = Rooms.Recent;
        _recentSeen = recent;
        Raw.Fill(net.recent_, new NetRecentPlayer("", "", false, false, false), recent.Count, 0x18, (i, at) =>
        {
            Raw.Text(at, recent[i].Account);
            Raw.Text(at + 0x8, recent[i].Name);
            Raw.Bool(at + 0x10, (recent[i].Bits & NamedAccount.FriendBit) != 0);
            Raw.Bool(at + 0x11, (recent[i].Bits & NamedAccount.AskedBit) != 0);
            Raw.Bool(at + 0x12, (recent[i].Bits & NamedAccount.AskedMeBit) != 0);
        });
        net.recentLoading_ = false;
        net.RecentVersion++;
        _log.LogInfo($"Game page: {recent.Count} recent players");
    }

    private static void FillRep(NetSystem net)
    {
        _repSeen = Rooms.Rep;
        _rep = Rooms.Rep is { } rep
            ? new NetGlobalRep(rep.Rep, rep.Prestige, RepRules.PerPrestige, RepRules.MaxPrestige, rep.BetLimit, RepRules.BetBase, RepRules.BetPerPrestige)
            : null;
        net.GlobalRepError = null;
        net.GlobalRepVersion++;
        _log.LogInfo(Rooms.Rep is { } now ? $"Game page: rep {now.Rep}, prestige {now.Prestige}, bets up to {now.BetLimit}, ranked {now.Ranked}" : "Game page: no rep");
    }

    // the game's own phone message, with its accept and decline
    private static void FillInvites(NetSystem net)
    {
        var invites = Rooms.Invites;
        _invitesSeen = invites;
        _invites ??= new Il2CppList.List<NetInvite>();
        var bucket = NetSystem.LobbyBucket();
        Raw.Fill(_invites, new NetInvite(0, "", "", "", "", "", false), invites.Count, 0x38, (i, at) =>
        {
            Raw.Long(at, invites[i].Id);
            Raw.Text(at + 0x8, invites[i].Account);
            Raw.Text(at + 0x10, invites[i].Name);
            Raw.Text(at + 0x18, invites[i].RoomCode);
            Raw.Text(at + 0x20, invites[i].RoomName);
            Raw.Text(at + 0x28, bucket);
        });
        net.ShowInvites(_invites);
        _log.LogInfo($"Game page: {invites.Count} room invites{(invites.Count > 0 ? $", last from {invites[invites.Count - 1].Name} to {invites[invites.Count - 1].RoomName}" : "")}");
    }

    private static bool AcceptInvite(NetSystem __instance, string textKey) => Answer(__instance, textKey, true);

    private static bool DeclineInvite(NetSystem __instance, string textKey) => Answer(__instance, textKey, false);

    private static bool Answer(NetSystem net, string textKey, bool accept)
    {
        if (!Live)
            return true;
        if (textKey == null || !uint.TryParse(textKey.Substring(textKey.IndexOf(':') + 1), out var id))
            return false;
        net.invites_.Remove(textKey);
        PlanetJem.Phone.PhoneController.RemoveImportantText(textKey);
        Rooms.AnswerInvite(id, accept);
        _log.LogInfo($"Game page: room invite {id} {(accept ? "accepted" : "declined")}");
        return false;
    }

    private static bool CanInvite(string account, ref bool __result)
    {
        if (!Live)
            return true;
        __result = InRoom && Rooms.InOwnRoom && ByAccount(account) == null && Rooms.Friends.Friends.Exists(f => f.Account == account && f.Online);
        return false;
    }

    private static void FillBoard(NetSystem net)
    {
        var rows = Rooms.Board;
        _boardSeen = rows;
        if (rows == null)
        {
            _board = null;
            return;
        }
        var mine = Rooms.Me is { } me ? rows.LastOrDefault(r => r.Account == me.Id) : default;
        _board = new NetLeaderboard(rows.Count, rows.Count, mine.Rank, mine.Rep);
        Raw.Fill(_board.Rows, new NetLeaderboardRow(0, "", "", 0), rows.Count, 0x20, (i, at) =>
        {
            Raw.Int(at, rows[i].Rank);
            Raw.Text(at + 0x8, rows[i].Account);
            Raw.Text(at + 0x10, rows[i].Name);
            Raw.Int(at + 0x18, rows[i].Rep + rows[i].Prestige * RepRules.PerPrestige);
        });
        net.LeaderboardError = null;
        net.LeaderboardVersion++;
        _log.LogInfo($"Game page: leaderboard with {rows.Count} rows, my place {mine.Rank}");
    }

    private static RoomMember? Member(string playerId) => InRoom && ModSession.SlotOf(playerId, out var slot) ? Rooms.Room.Member(slot) : null;

    private static RoomMember? ByAccount(string account)
    {
        if (!InRoom || string.IsNullOrEmpty(account))
            return null;
        foreach (var member in Rooms.Room.Members)
        {
            if (member.Account == account && member.Slot != Rooms.Room.You)
                return member;
        }
        return null;
    }

    private static string Mine => InRoom ? ModSession.IdOf(Rooms.Room.You) : null;

    private static void Done(Il2CppSystem.Action<string> done, string what)
    {
        _log.LogInfo($"Game page: {what}");
        done?.Invoke(null);
    }

    private static bool Status(ref NetStatus __result)
    {
        if (!Live)
            return true;
        __result = Rooms.InAnyRoom ? NetStatus.Joined : Time.unscaledTime < _joiningUntil ? NetStatus.Connecting : NetStatus.Offline;
        return false;
    }

    private static bool IsOnline(ref bool __result)
    {
        if (!Live)
            return true;
        __result = Rooms.InAnyRoom;
        return false;
    }

    private static bool NeedsSignIn(ref bool __result) => No(ref __result);

    private static bool TermsPending(ref bool __result) => No(ref __result);

    private static bool No(ref bool __result)
    {
        if (!Live)
            return true;
        __result = false;
        return false;
    }

    private static bool CanUseFriends(ref bool __result)
    {
        if (!Live)
            return true;
        __result = true;
        return false;
    }

    private static bool GlobalRep(ref NetGlobalRep __result)
    {
        if (!Live)
            return true;
        __result = _rep;
        return false;
    }

    private static bool Leaderboard(ref NetLeaderboard __result)
    {
        if (!Live)
            return true;
        __result = _board;
        return false;
    }

    private static bool OnlineCode(ref string __result)
    {
        if (!Live)
            return true;
        __result = InRoom ? Presence.RoomCode(Rooms.Room.Code) : null;
        return false;
    }

    private static bool RoomName(ref string __result)
    {
        if (!Live)
            return true;
        __result = !InRoom ? null : Rooms.InOwnRoom ? Rooms.Room.Name : "HUB";
        return false;
    }

    private static bool RoomTitle(ref string __result)
    {
        if (!RoomName(ref __result))
            __result += CodeTag;
        return !Live;
    }

    private static bool RoomTitleCode(ref string __result)
    {
        if (!Live)
            return true;
        __result = CodeTag;
        return false;
    }

    private static string CodeTag => InRoom && Rooms.InOwnRoom ? $" [{Rooms.Room.Code}]" : "";

    private static bool IsRoomPrivate(ref bool __result)
    {
        if (!Live)
            return true;
        __result = InRoom && Rooms.Room.Private;
        return false;
    }

    private static bool IsRoomClassicCollisions(ref bool __result)
    {
        if (!Live)
            return true;
        __result = InRoom && Rooms.Room.Collision == CollisionMode.Classic;
        return false;
    }

    private static bool CanReport(ref bool __result)
    {
        if (!Live)
            return true;
        __result = InRoom;
        return false;
    }

    private static bool RoomSizeLimit(ref int __result)
    {
        if (!Live)
            return true;
        __result = Rooms.Me?.MaxRoomPlayers ?? FallbackRoomSize;
        return false;
    }

    private static bool RoomAccountOf(string playerId, ref string __result)
    {
        if (!Live)
            return true;
        __result = Member(playerId)?.Account;
        return false;
    }

    private static bool RoomPlayerIdOf(string account, ref string __result)
    {
        if (!Live)
            return true;
        __result = ByAccount(account) is { } member ? ModSession.IdOf(member.Slot) : null;
        return false;
    }

    private static bool AccountOfPlayer(string playerId, ref string __result) => RoomAccountOf(playerId, ref __result);

    private static bool CanManage(string playerId, ref bool __result)
    {
        if (!Live)
            return true;
        __result = Rooms.IRun && Member(playerId) != null && playerId != Mine;
        return false;
    }

    private static bool CanStartVote(string playerId, ref bool __result)
    {
        if (!Live)
            return true;
        __result = Member(playerId) != null && playerId != Mine && Rooms.Room.Members.Count >= MinVoters;
        return false;
    }

    private static bool KickFromRoom(string playerId, Il2CppSystem.Action<string> done, ref bool __result) => Throw(playerId, false, done, ref __result);

    private static bool BanFromRoom(string playerId, Il2CppSystem.Action<string> done, ref bool __result) => Throw(playerId, true, done, ref __result);

    private static bool Throw(string playerId, bool ban, Il2CppSystem.Action<string> done, ref bool __result)
    {
        if (!Live)
            return true;
        __result = Member(playerId) is { } member;
        if (__result)
        {
            Rooms.Kick(Member(playerId).Value.Slot, ban);
            Done(done, $"{(ban ? "ban" : "kick")} slot {Member(playerId).Value.Slot}");
        }
        return false;
    }

    private static bool HandOverRoom(string playerId, Il2CppSystem.Action<string> done, ref bool __result)
    {
        if (!Live)
            return true;
        __result = Member(playerId) != null;
        if (__result)
        {
            Rooms.Set(RoomField.HandOver, Member(playerId).Value.Slot);
            Done(done, $"hand the room to slot {Member(playerId).Value.Slot}");
        }
        return false;
    }

    private static bool StartVote(string playerId, string action, string reason, Il2CppSystem.Action<string> done, ref bool __result)
    {
        if (!Live)
            return true;
        __result = Member(playerId) != null;
        if (__result)
        {
            Rooms.VoteOn(action == NetRoomVote.BAN ? VoteAction.Ban : VoteAction.Kick, Member(playerId).Value.Slot, reason ?? "");
            Done(done, $"start a {action} vote on slot {Member(playerId).Value.Slot}, reason \"{reason}\"");
        }
        return false;
    }

    private static bool SetRoomPrivate(bool isPrivate, Il2CppSystem.Action<string> done, ref bool __result)
    {
        if (!Live)
            return true;
        __result = Rooms.IRun;
        if (__result)
        {
            Rooms.Set(RoomField.Private, isPrivate ? (byte)1 : (byte)0);
            Done(done, $"room access {(isPrivate ? "code only" : "public")}");
        }
        return false;
    }

    private static bool SetRoomCollisions(bool classic, Il2CppSystem.Action<string> done, ref bool __result)
    {
        if (!Live)
            return true;
        __result = Rooms.IRun;
        if (__result)
        {
            Rooms.Set(RoomField.Collision, (byte)(classic ? CollisionMode.Classic : CollisionMode.Dynamic));
            Done(done, $"room collisions {(classic ? "classic" : "dynamic")}");
        }
        return false;
    }

    private static bool SendBlock(string account, int flags, Il2CppSystem.Action<string> done)
    {
        if (!Live)
            return false;
        Rooms.BlockAccount(account, (byte)flags, ByAccount(account)?.Slot ?? Protocol.NoSlot);
        Done(done, $"player settings for {account}: {flags}");
        return false;
    }

    private static bool AcceptFriend(string account, Il2CppSystem.Action<string> done) => Befriend(FriendAction.Accept, account, done);

    private static bool DeclineFriend(string account, Il2CppSystem.Action<string> done) => Befriend(FriendAction.Decline, account, done);

    private static bool CancelFriendRequest(string account, Il2CppSystem.Action<string> done) => Befriend(FriendAction.Cancel, account, done);

    private static bool RemoveFriend(string account, Il2CppSystem.Action<string> done) => Befriend(FriendAction.Remove, account, done);

    private static bool SendFriendRequest(string account, Il2CppSystem.Action<string> done) => Befriend(FriendAction.Request, account, done);

    private static bool InviteToRoom(string account, Il2CppSystem.Action<string> done) => Befriend(FriendAction.Invite, account, done);

    private static bool Befriend(FriendAction action, string account, Il2CppSystem.Action<string> done)
    {
        if (!Live)
            return false;
        Rooms.FriendDo(action, account, ByAccount(account)?.Slot ?? Protocol.NoSlot);
        Done(done, $"friends: {action} {account}");
        return false;
    }

    private static bool Report(string playerId, string reason, Il2CppSystem.Action<string> done, ref bool __result)
    {
        if (!Live)
            return true;
        __result = Member(playerId) != null;
        if (__result)
        {
            Rooms.Report(ReportKind.Player, Member(playerId).Value.Slot, 0, "", reason);
            Done(done, $"report slot {Member(playerId).Value.Slot}: {reason}");
        }
        return false;
    }

    private static bool ReportChatLine(long id, string reason, Il2CppSystem.Action<string> done, ref bool __result)
    {
        if (!Live)
            return true;
        __result = InRoom;
        if (__result)
        {
            Rooms.Report(ReportKind.ChatLine, Protocol.NoSlot, id, "", reason);
            Done(done, $"report chat line {id}: {reason}");
        }
        return false;
    }

    private static bool ReportLivery(string account, string reason, Il2CppSystem.Action<string> done, ref bool __result)
    {
        if (!Live)
            return true;
        __result = ByAccount(account) != null;
        if (__result)
        {
            Rooms.Report(ReportKind.Livery, ByAccount(account).Value.Slot, 0, account, reason);
            Done(done, $"report the livery of slot {ByAccount(account).Value.Slot}: {reason}");
        }
        return false;
    }

    private static bool ReportRoomName(string code, string name, Il2CppSystem.Action<string> done)
    {
        if (!Live)
            return false;
        Rooms.Report(ReportKind.RoomName, Protocol.NoSlot, 0, code, name);
        Done(done, $"report the name of room {code}");
        return false;
    }

    private static bool ReportLeaderboardName(string account, Il2CppSystem.Action<string> done)
    {
        if (!Live)
            return false;
        Rooms.Report(ReportKind.LeaderboardName, Protocol.NoSlot, 0, account, "");
        Done(done, $"report the leaderboard name of {account}");
        return false;
    }

    private static bool ResetGlobalRep(Il2CppSystem.Action<string> done)
    {
        _log.LogInfo("Game page: reset of global rep asked, NRMP has none yet");
        done?.Invoke("unavailable");
        return false;
    }

    private static bool AskRewardCall() => false;

    private static bool RefreshLeaderboard()
    {
        if (Live)
            Rooms.WantBoard();
        return false;
    }

    private static bool RefreshRecentPlayers()
    {
        if (Live)
            Rooms.FriendDo(FriendAction.Recent, "");
        return false;
    }

    private static bool RefreshFriends() => false;

    private static bool RefreshGlobalRep() => false;

    private static bool SearchRooms(ref bool __result)
    {
        __result = Live;
        if (Live)
            Rooms.RefreshList(Time.unscaledTime);
        return false;
    }

    public const float QuietSeconds = 3f;
    public static float QuietUntil;
    public const float DeafSeconds = 0.75f;
    public static float DeafUntil;

    // the game only takes three letters and then three digits, our codes mix them
    private static bool CleanCode(string typed, ref string __result)
    {
        var code = Online.BareCode(typed);
        if (code.Length > Protocol.RoomCodeLength)
            code = code[..Protocol.RoomCodeLength];
        __result = code.Length > 3 ? $"{code[..3]}-{code[3..]}" : code;
        return false;
    }

    private static bool JoinOnline(string code, ref bool __result)
    {
        __result = Live;
        if (!Live)
            return false;
        _refusal = null;
        _joiningUntil = Time.unscaledTime + JoinSeconds;
        Rooms.Join(code ?? "");
        _log.LogInfo($"Game page: join {(string.IsNullOrEmpty(code) ? "the HUB" : $"room {code}")}");
        return false;
    }

    private static bool HostOnline(int maxPlayers, string name, bool isPrivate, bool classicCollisions, ref bool __result)
    {
        __result = Live;
        if (!Live)
            return false;
        _refusal = null;
        _joiningUntil = Time.unscaledTime + JoinSeconds;
        Rooms.Create(name ?? "", isPrivate, maxPlayers, classicCollisions ? CollisionMode.Classic : CollisionMode.Dynamic);
        _log.LogInfo($"Game page: create room \"{name}\", {maxPlayers} players, {(isPrivate ? "code only" : "public")}, {(classicCollisions ? "classic" : "dynamic")} collisions");
        return false;
    }

    private static bool Leave()
    {
        if (!Live)
            return true;
        if (Rooms.InAnyRoom)
        {
            Rooms.Leave();
            _log.LogInfo("Game page: leave the room");
        }
        return false;
    }

    private static bool TryGetPingToHost(PlanetJem.Net.PlayerSlot slot, ref int ms, ref bool __result)
    {
        if (!Live)
            return true;
        // the server is the host here. its pings are one way, the page shows round trips
        ms = Host.PingOf(slot.Value) * 2;
        __result = ms >= 0;
        return false;
    }

    // the way to another player and back leads over the server
    public static int RttTo(byte slot)
    {
        if (!InRoom || slot == Rooms.Room.You)
            return -1;
        int mine = Host.PingOf(Rooms.Room.You), theirs = Host.PingOf(slot);
        return mine < 0 || theirs < 0 ? -1 : (mine + theirs) * 2;
    }

    private static bool JoinText(ref string __result)
    {
        if (!Live)
            return true;
        __result = _refusal ?? "The server did not answer";
        return false;
    }

    public static string Describe()
    {
        var page = OnlineScreen.Page;
        if (page == null)
            return "page closed";
        var net = GameMaster.Net;
        var text = $"native {OnlineScreen.Native}, live {Live}, status {net.Status}, view {page.view_}, tab {page.tab_}, room tab {page.roomTab_}, title \"{page.title_}\", "
            + $"status line \"{(page.status_ != null && page.status_.gameObject.activeSelf ? page.status_.Text : "")}\", focus {page.focus_}/{page.playerFocus_}/{page.accountFocus_}, rows {page.list_.Count}:";
        for (var i = 0; i < page.list_.Count && i < 24; i++)
        {
            var row = page.list_.GetRow(i);
            var cells = new List<string>();
            for (var c = 0; c < row.cells_.Length; c++)
            {
                var cell = row.cells_[c];
                if (cell != null && cell.gameObject.activeInHierarchy && !string.IsNullOrEmpty(cell.Text))
                    cells.Add(cell.Text);
            }
            text += $" {(row.focus_ != null && row.focus_.activeSelf ? "*" : "")}[{string.Join(" | ", cells)}]";
        }
        return text + $" hints: {OnlineScreen.HintLabels}";
    }
}

// interop hands a struct with references over as a boxed object and a List<T> of it keeps the box, the game wants the bytes
internal static unsafe class Raw
{
    private static readonly Dictionary<IntPtr, List<nint>> Kept = new();
    private static List<nint> _keeping;

    public static void Fill<T>(Il2CppList.List<T> list, T blank, int count, int size, Action<int, IntPtr> write)
    {
        while (list.Count < count)
            list.Add(blank);
        var had = list.Count;
        var data = *(IntPtr*)(list.Pointer + 2 * IntPtr.Size) + 4 * IntPtr.Size;
        new Span<byte>((void*)data, had * size).Clear();
        Kept.TryGetValue(list.Pointer, out var before);
        Kept[list.Pointer] = _keeping = new List<nint>();
        for (var i = 0; i < count; i++)
            write(i, data + i * size);
        _keeping = null;
        if (before != null)
        {
            foreach (var handle in before)
                IL2CPP.il2cpp_gchandle_free(handle);
        }
        *(int*)(list.Pointer + 3 * IntPtr.Size) = count;
        (*(int*)(list.Pointer + 3 * IntPtr.Size + sizeof(int)))++;
    }

    // written past the collector's write barrier, so each one is held by hand until the list is filled again
    public static void Text(IntPtr at, string text)
    {
        var made = IL2CPP.ManagedStringToIl2Cpp(text ?? "");
        _keeping?.Add(IL2CPP.il2cpp_gchandle_new(made, false));
        *(IntPtr*)at = made;
    }

    public static IntPtr Data<T>(Il2CppList.List<T> list) => *(IntPtr*)(list.Pointer + 2 * IntPtr.Size) + 4 * IntPtr.Size;

    public static string Read(IntPtr at) => *(IntPtr*)at == IntPtr.Zero ? "" : IL2CPP.Il2CppStringToManaged(*(IntPtr*)at);

    public static bool Flag(IntPtr at) => *(byte*)at != 0;

    public static int Number(IntPtr at) => *(int*)at;

    public static void Int(IntPtr at, int value) => *(int*)at = value;

    public static void Long(IntPtr at, long value) => *(long*)at = value;

    public static void Bool(IntPtr at, bool value) => *(byte*)at = value ? (byte)1 : (byte)0;
}
#endif
