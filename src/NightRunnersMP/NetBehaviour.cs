using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using Il2CppInterop.Runtime.Attributes;
using LiteNetLib;
using LiteNetLib.Utils;
using NightRunnersMP.Shared;
using PlanetJem.Core.FloatingOrigin;
#if GAME_ONLINE
using PlanetJem.Input;
using PlanetJem.Phone;
using PlanetJem.UI.Pause;
#endif
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Num = System.Numerics;

namespace NightRunnersMP;

public class NetBehaviour : MonoBehaviour
{
    // the newest protocol an older server still takes
    private const ushort LegacyVersion = Protocol.RoomsVersion - 1;
    private const int TicketRefreshSeconds = 6 * 3600;
    private const float SlowTicketSeconds = 5f;
    private const string NoMap = "\n\n";
    private const float ReconnectSeconds = 5f;
    private const int NameLabelRange = 100;
    private const float NameFadeStart = 75f;
    private const float NamePixelStart = 45f;
    private const int NamePixelSteps = 3;
    private const int NamePixelNear = 2;
    // the server lets a few blobs a second through, a hammered horn key would use them all up
    private const float SignalGapSeconds = 0.35f;
    // blobs from before i joined come in a burst, a flash in there could be minutes old
    private const float DuelQuietSeconds = 3f;
    private const float TagSettleSeconds = 2f;
    private float _tagsBackAt;
    // players further than this keep the placeholder (and stay hidden), a spawn only starts once they come closer
    private const float LoadMetres = 300f;
    // a spawned car stays until it's this far, so someone on the edge doesn't flick on and off
    private const float UnloadMetres = 400f;
    private const float RestSeconds = 2f;
    private const float PaintSeconds = 1f;
    // a car whose paint keeps changing (paint shop, another mod) would have everyone repaint it every second
    private const float PaintGapSeconds = 3f;
    private const float NameTagHeight = 2f;
    private const float WalkerTagHeight = 0.3f;
    private const string CrewChatCommand = "/c ";
    private const string AgreeCommand = "/agree";
    private const int QueueReplyBytes = 14;
    private const int WalkSendMs = 100;
    private const int WalkHeartbeatMs = 400;
    private const float WalkMoveMetres = 0.01f;
    private const int PingShareMs = 5000;
    private const int PingShareStep = 5;
    private static readonly string[] PlaceholderShaders =
        { "Unlit/Color", "Legacy Shaders/Diffuse", "Sprites/Default", "UI/Default", "Hidden/Internal-Colored" };
    private static readonly Color PlaceholderColor = new(0.8f, 0.25f, 0.1f, 1f);

    public static ManualLogSource Log;
    public static string Host;
    public static int Port;
    public static string JoinKey;
    public static bool CanJoin(ServerEntry server) => server.Fits(Protocol.Version) || server.Fits(LegacyVersion);

    public static bool LocalHost => string.IsNullOrWhiteSpace(Host) || Host is "127.0.0.1" or "localhost";
    public static bool SpawnRealCars;
    public static bool PredictCars;
    public static RCC_CarControllerV3 LocalCar;

    private readonly NetDataWriter _writer = new();
    private readonly SendPacer _pacer = new();
    private long _sentStateMs;
#if GAME_ONLINE
    public static bool GameCars = true;

    private GamePacer _gamePacer = new();
    private GameNet _gameNet;
    private ModdedCars _modded;
    private readonly CarSheet _sheet = new();
    private FreeWalk _freeWalk;
    private readonly NetDataWriter _gameWriter = new();
#endif
    private readonly Health _health = new();
    private readonly Dictionary<byte, Remote> _remotes = new();
    private readonly OriginFrame _origin = new();
    private RemoteCars _cars;
    private Parking _parking;
    private RemoteWalkers _walkers;
    private RemoteBuilds _builds;
    private LiverySync _liveries;
    private RemoteSound _sound;
    private bool _engineOn;
    private RemoteWheels _wheels;
    private readonly RemoteLights _lights = new();
    private readonly TestInput _testInput = new();
    private PlayerCards _cards;
    private readonly List<byte> _here = new();

    private Listener _listener;
    private Online _rooms;
    // the server is from before rooms, so this game talks to it the old way
    private bool _legacy;
    private System.Threading.Tasks.Task<string> _ticketWork;
    private System.Threading.Tasks.Task<string> _refreshWork;
    private float _ticketAt;
    private float _ticketAsked;
    private ulong _queue;
    private ushort _rulesAsked;
    private ushort _sequence;
    private NetManager _net;
    private NetPeer _peer;
    private const float SoloNoticeSeconds = 5f;
    private bool _welcomed;
    private bool _fatal;
    private RejectReason _refusedFor;
    private byte _myId;
    private string _myName = "";
    // "" is the HUB, null = picks one on the room window
    private string _lastRoom;
    private string _steamName = "";
    private byte[] _myPng;
    private Texture2D _myAvatar;
    private bool _myHasPicture;
    private int _sentCar;
    private byte[] _sentPaint;
    private byte[] _sentFinish;
    private byte[] _sentBuild;
    private byte[] _sentStats;
    private string _sentMap;
    private byte[] _sentCharacter;
    private byte[] _sentOutfit;
    private byte[] _sentPose;
    private int _sentChatColour;
    private int _chatColour;
    private bool _buildDue = true;
    private float _nextPaint;
    private float _paintSentAt = float.MinValue;
    private float _nextConnect;
    private int _tries;
    private long _nextSendMs;

    // the moment this frame shows, what the local car moves by. clock read mid frame is off by however long the frame took so far
    // and a remote car alongside you shakes at speed
    private double _frameMs;

    // everyone's ping to the server, mine plus theirs is how old their car's state is when it gets here
    private readonly Dictionary<byte, int> _pings = new();
    private int _sentPing = -1;
    private long _nextPingMs;

    private long _nextWalkMs;
    private long _walkSentMs;
    private Vector3 _walkSent;
    private float _walkYawSent;
    private bool _labelErrorLogged;
    private string _status = "offline";
    private string _problem;
    private Material _placeholderMaterial;

    private RCC_CarControllerV3 _car;
    private CrashGuard _crash;
    private CarHits _hits;
    private Rigidbody _carBody;
    private Vector3 _stepVelocity;
    private ushort _scene;
    private string _sceneName;
    private GodConstant.Scene_currentType _lastSceneType;
    private GodConstant.MeetSpots_All _lastStop;

    public static BepInEx.Configuration.ConfigEntry<bool> PlayerCollisions;
    public static GodConstant.MeetSpots_All SpawnStop;
    public static bool SkipIntro;

    public NetBehaviour(IntPtr ptr) : base(ptr) { }

    private Lobby _lobby;
    private GarageTv _tv;
    private ServerBrowser _browser;
    private MultiplayerMenu _menu;
    private ChatBox _chat;
#if GAME_ONLINE
    private bool GameRuns => _gameNet.Running;
#else
    private bool GameRuns => false;
#endif
    private HideUi _hideUi;
    private CarDoors _doors;
    private byte _sentDoors;
    private Traffic _traffic;
    private TrafficSync _shared;
    private byte _sentTrafficFlags;
    private readonly List<Num.Vector3> _watchers = new();
    private PlayerRace _race;
    private RaceCall _call;
    private Teleports _teleports;
    private Maps _maps;
    private string _soloNotice;
    private float _soloNoticeUntil;
#if GAME_ONLINE
    private DriftScore _drift;
    private Ride _ride;
#endif
    private CrewState _crews;
    private string _steamId = "";
    private readonly Dictionary<long, (ChatLook Look, Texture2D Picture)> _looks = new();
    // from the welcome, what this pc signs so the server knows it's the same pc as last time
    private byte[] _nonce;
    private CarPicker _picker;
    private EntryWatch _entries;
    private bool _online;
    private CarSignals _signals;
    private byte _sentSignals;
    private float _signalsSentAt;
    private Duel _duel;
    // low, clear of the chat box and the name tags
    private const float WatchBannerAt = 0.9f;
    private Spectate _spectate;
    private Bets _bets;
    private byte _sentRace = Protocol.NoRacer;
    private float _welcomedAt;
    private readonly NetStats _stats = new();
    private readonly StatusLine _statusLine = new();
    private string _bar;
    private GUIContent _barContent;
    private string _barDrawn;
    private string _barStatus;
    private int _barPlayers = -1;
    private float _barWidth;
    private Func<Remote, bool> _isParked;

    private void Start()
    {
        _cars = new RemoteCars(Log);
        _parking = new Parking(Log);
        _walkers = new RemoteWalkers(Log);
        _builds = new RemoteBuilds(Log);
        _liveries = new LiverySync(Log, SendRace, _builds);
        _sound = new RemoteSound();
        _wheels = new RemoteWheels(_builds);
        _cards = new PlayerCards(Log);
        _cars.CarReady = StartBuild;
        _builds.Spawning = () => _cars.Busy;
        _lobby = new Lobby(Log, SetOnline, SkipIntro);
        _tv = new GarageTv(Log, ReadSteam, () => _online, SetOnline, OpenServers, AskStatus);
        Web.Log = Log;
        _browser = new ServerBrowser(AskStatus, BepInEx.Paths.ConfigPath);
        _picker = new CarPicker(Log, _cars);
#if GAME_ONLINE
        CarScreen.Picker = _picker;
        CarScreen.Cars = _cars;
#endif
        _entries = new EntryWatch(Log);
        // tools/two-players.bat runs two games, the one you tabbed out of has to keep going
        // the game has no setter for this in its dll, so it may not take
        if (Environment.GetEnvironmentVariable("NRMP_TEST") != null)
        {
            try
            {
                Application.runInBackground = true;
            }
            catch (Exception e)
            {
                Log.LogWarning($"Run in background failed: {e.Message}");
            }
        }
        _chat = new ChatBox(Log, SendChat) { Me = () => _myId, StaffOf = slot => _rooms.Room?.Member((byte)slot)?.Staff ?? Staff.None, CrewColour = crew => _crews?.ColourOf(crew), PickOf = slot => slot == _myId ? ChatBox.Picked : _remotes.TryGetValue((byte)slot, out var picker) ? picker.ChatColour : 0 };
        _rooms = new Online(Log, [HideFromIl2Cpp] (w) => _peer?.Send(w, DeliveryMethod.ReliableOrdered), text => _chat.AddNotice(text), FindPlayer,
            slot => slot == _myId ? "You" : _remotes.TryGetValue(slot, out var named) ? named.Name : "Someone", ShowLine, id => _chat.Hide(id))
        {
            Changed = () =>
            {
                _status = _rooms.InOwnRoom ? $"online as {_myName} in {SafeText.Clean(_rooms.Room.Name, Protocol.MaxRoomNameLength)}"
                    : _rooms.InAnyRoom ? $"online as {_myName} in the HUB" : "online, in no room";
                if (_peer != null)
                    _lastRoom = _rooms.InAnyRoom ? _rooms.Room.Code : null;
                // out of every room the server sends no cars and no goodbyes, the last ones would stand there for good
                if (!_rooms.InAnyRoom)
                    _bets.Clear();
                if (!_rooms.InAnyRoom && _remotes.Count > 0)
                {
                    Log.LogInfo($"In no room, {_remotes.Count} players from the last one cleared");
                    ClearRemotes();
                    _shared.Reset();
                }
#if GAME_ONLINE
                _gameNet.Sync(_rooms.Room, _rooms.Room?.You ?? _myId);
#endif
            },
            Pinged = (slot, ping) => _pings[slot] = ping,
        };
        _bets = new Bets(Log, BepInEx.Paths.ConfigPath, [HideFromIl2Cpp] (w) => _peer?.Send(w, DeliveryMethod.ReliableOrdered), text => _chat.AddNotice(text),
            slot => slot == _myId ? _myName : _remotes.TryGetValue(slot, out var named) ? named.Name : "Someone", () => _myId);
        Account.Load(BepInEx.Paths.ConfigPath, Log);
#if GAME_ONLINE
        _gameNet = new GameNet(Log, SendGame);
        _modded = new ModdedCars(Log, SendRace, GetGame);
        _freeWalk = new FreeWalk(Log, _gameNet.SendWalk, p => _origin.ToWorld(ToNum(p), RefreshOrigin()), w => ToUnity(_origin.ToLocal(w, RefreshOrigin())), () => _scene);
        _gameNet.Walk = _freeWalk;
        GameHooks.Net = _gameNet;
        GameHooks.Say = SendChat;
        GameHooks.ChatColor = _chat.NameColor;
        GameHooks.Race = _rooms.GameRace;
        GameHooks.Notice = text => _chat.AddNotice(text);
        GameHooks.KnowsTies = slot => _remotes.TryGetValue(slot, out var rival) && rival.KnowsTies;
        LiverySync.Shared = () => GodConstant.Instance?.gameSettings is not { game_shareLivery: 0 };
        _liveries.Shows = ShowsLivery;
        GameHooks.Vote = _rooms.CastVote;
        _rooms.GameVote = GameHooks.ShowVote;
        _parking.GameOwns = () => _gameNet.Running;
        _gameNet.OtherCars = cars =>
        {
            if (_car != null)
                cars.Add((_myId, _car, _myName));
            foreach (var remote in _remotes.Values)
                if (remote.Controller != null)
                    cars.Add((remote.Id, remote.Controller, remote.Name));
        };
        _walkers.GameDraws = _gameNet.Covers;
        GameHooks.Others = PlatedOthers;
#endif
#if GAME_ONLINE
        OnlineScreen.Hooks = new OnlineScreen.Host
        {
            Rooms = _rooms, Browser = _browser, Join = JoinServer, GoOffline = () => SetOnline(false), IsOnline = () => _online, IsWelcomed = () => _welcomed || _peer != null && _rooms.Me != null,
            Status = () => _fatal && _problem != null ? _problem : _status, RulesAsked = () => _rulesAsked != 0, Outdated = () => _fatal && _refusedFor == RejectReason.VersionMismatch, AgreeRules = () => SendChat(AgreeCommand),
            TeleportTo = TeleportToRow,
            Bets = _bets, Watch = WatchRace, Watching = () => _spectate.Active, SwitchSeat = () => _spectate.Switch(),
            StopWatching = StopWatching,
            Watched = () => _spectate.Active && _spectate.Target != null ? _spectate.Target.Id : Protocol.NoSlot,
            PingOf = slot => slot == _myId ? _peer?.Ping ?? -1 : _pings.TryGetValue(slot, out var ping) ? ping : -1,
            Players = () => _remotes.Values.OrderBy(r => r.Id).Select(r => (r.Name, _pings.TryGetValue(r.Id, out var ping) ? ping : -1)).Prepend((_myName, _peer?.Ping ?? -1)).ToList(),
        };
#endif
        _hideUi = new HideUi(Log);
        _doors = new CarDoors(Log);
        _traffic = new Traffic(Log);
        _shared = new TrafficSync(Log, _traffic, [HideFromIl2Cpp] (w, method) => _peer?.Send(w, method));
        _race = new PlayerRace(Log, SendRace, () => _parking.CurrentSpot, _remotes, text => _chat.AddNotice(text), () => PlayerStats.OwnTag(_myName));
        _call = new RaceCall(Log, _race, () => PlayerStats.OwnTag(_myName));
        _crews = new CrewState(SendCrewCommand);
#if GAME_ONLINE
        CrewScreen.Hooks = new CrewScreen.Host
        {
            Crews = _crews, IsWelcomed = OnlineScreen.Hooks.IsWelcomed, HasSteam = () => _steamId.Length > 0,
            Loose = () => _remotes.Values.Where(r => !r.IsBot && r.Crew.Length == 0).OrderBy(r => r.Id).Select(r => (r.Id, r.Name)).ToList(),
        };
#endif
        _teleports = new Teleports(Log, _parking.Leave, Tell);
        _crash = new CrashGuard(Log, text => _chat.AddNotice(text));
        _hits = new CarHits(Log, SendHit);
        _isParked = IsParked;
        _maps = new Maps(Log, _teleports, Tell) { Changed = () => { _crash.Reset(); UpdateScene(); } };
#if GAME_ONLINE
        _drift = new DriftScore
        {
            Banked = score =>
            {
                if (!_welcomed)
                    return;
                if (_maps.Current == null)
                    _rooms.SendDrift(DriftBoard.HarunaRoom, score);
                else if (_maps.Current.Id == "ebisu")
                    _rooms.SendDrift(DriftBoard.EbisuRoom, score);
            },
        };
        MapScreen.Hooks = new MapScreen.Host
        {
            Maps = _maps, Teleports = _teleports, Others = () => _remotes.Values, ToPlayer = remote => _teleports.ToPlayer(remote, LocatePlayer, false, true),
            Blocked = () => _freeWalk.Out ? "Get back in your car first"
                : _race.Busy || _duel.Busy || _teleports.Busy || _maps.Busy || _spectate.Active || PlanetJem.Multiplayer.NetSystem.CurrentPlayerRace != null ? "Finish what you're doing first" : null,
        };
#endif
        _signals = new CarSignals(Log);
        _duel = new Duel(Log, _remotes, text => _chat.AddNotice(text));
        _spectate = new Spectate(Log, _teleports, LocatePlayer, p => _origin.ToWorld(ToNum(p), RefreshOrigin()), w => ToUnity(_origin.ToLocal(w, RefreshOrigin())),
            _remotes, text => _chat.AddNotice(text));
#if GAME_ONLINE
        _ride = new Ride(Log, _remotes, _freeWalk, _spectate, text => _chat.AddNotice(text)) { Indoors = remote => _gameNet.Indoors(remote.Id) };
        _spectate.InRace = remote => _bets.RaceOf(remote.Id) != null || remote.Racing;
        _spectate.RivalOf = remote => _bets.RaceOf(remote.Id) is { } race && _remotes.TryGetValue(race.First == remote.Id ? race.Second : race.First, out var rival) ? rival : null;
        _battle = new CrewBattle(new CrewBattle.Host
        {
            Crews = _crews, Spectate = _spectate, Remotes = _remotes, Me = () => _myId, Car = () => _car, Races = () => _gameNet.Running ? _gameNet.Races : null,
            Busy = () => _race.Busy || _duel.Busy || _teleports.Busy || _maps.Busy || _freeWalk.Out, Send = [HideFromIl2Cpp] (w) => _peer?.Send(w, DeliveryMethod.ReliableOrdered), Say = text => _chat.AddNotice(text),
            Staging = () => _stage.Playing || !_stage.Results && _stage.Ending(_spectate.Target),
        });
        CrewScreen.Hooks.Battle = _battle;
        _stage = new WatchStage(Log, [HideFromIl2Cpp] (w) => _peer?.Send(w, DeliveryMethod.ReliableOrdered), w => ToUnity(_origin.ToLocal(w, RefreshOrigin())), _spectate, _gameNet.Beside);
        _gameNet.View.Cutscene = () => _stage.InCutscene;
        _freeWalk.Cutscene = () => _stage.InCutscene;
        _gameNet.View.SameRoad = slot => _remotes.TryGetValue(slot, out var remote) && remote.Interp.HasData && remote.Interp.Scene == _scene;
        _spectate.Staged = _stage.Knows;
        _spectate.Ending = _stage.Ending;
        _spectate.OnTrack = remote => _gameNet.SceneOf(remote.Id) >= 192 && remote.Body != null && remote.Body.activeSelf;
        _spectate.SwitchHint = () => $"  ·  {GameInput.GetBindingDisplayName(SwitchKey)} TO SWITCH";
        _spectate.Begun = _traffic.Clear;
        _spectate.StopHint = "ONLINE > RACES TO STOP, PHONE > GAMBLE TO BET";
        RaceRank.Hooks = new RaceRank.Host
        {
            Send = SendRace,
            Me = () => _myId,
            NameOf = slot => slot == _myId ? _myName : _remotes.TryGetValue(slot, out var remote) ? remote.Name : "?",
        };
        PhoneGamble.Hooks = new PhoneGamble.Host
        {
            Bets = _bets,
            Watched = () => _spectate.Riding && _spectate.Target != null ? _spectate.Target.Id : Protocol.NoSlot,
            NameOf = slot => slot == _myId ? _myName : _remotes.TryGetValue(slot, out var remote) ? remote.Name : "?",
        };
#endif
        _menu = new MultiplayerMenu(Log, _picker, _crews, _race, _teleports, _maps, LocatePlayer, ApplyCollisions, _traffic,
            _stats, _spectate, () => !_race.Busy && !_duel.Busy && !_teleports.Busy && !_maps.Busy && _maps.Current == null, _browser, JoinServer, _rooms);
        // bots have no setting to send, they're always solid
        RemoteCars.TheyAreSolid = car => _remotes.Values.FirstOrDefault(r => r.Car == car) is not { } r || r.IsBot || r.Drive.Solid && !_rooms.GhostWith(r.Id);
        _listener = new Listener(this);
        _net = new NetManager(_listener) { AutoRecycle = true, DisconnectTimeout = 10000, EnableStatistics = true, UnconnectedMessagesEnabled = true };
        _net.Start();
        // no GUILayout anywhere so OnGUI can skip the layout pass
        useGUILayout = false;
    }

    private void OpenServers()
    {
#if !GAME_ONLINE
        _menu.OpenServers();
#endif
    }

#if GAME_ONLINE
#if GAME_ONLINE
    private const InputActionId SwitchKey = InputActionId.DriveHandbrake;
    private CrewBattle _battle;
    private WatchStage _stage;

    private void StopWatching()
    {
        if (_battle.Following != 0)
            _battle.Leave();
        else if (_spectate.Held)
            _chat.AddNotice("Your crew battle isn't over, you watch till the last race");
        else
            _spectate.Stop("Stopped watching");
    }

    [HideFromIl2Cpp]
    private string WatchRace(byte slot)
    {
        if (!_remotes.TryGetValue(slot, out var remote))
            return "That player left";
        if (!Bets.WatchEnabled)
            return "Watching races is switched off in the mod's settings";
        if (_spectate.Active || _battle.Active)
            return "You're watching a race already";
        if (_race.Busy || _duel.Busy || _teleports.Busy || _maps.Busy || PlanetJem.Multiplayer.NetSystem.CurrentPlayerRace != null)
            return "Finish what you're doing first, then watch the race";
        var started = _spectate.Start(remote, _car);
        Log.LogInfo($"Watch: {remote.Name} (slot {slot}), {(started ? "going there" : "not started")}, their car is in scene {_gameNet.SceneOf(slot)}, mine in {_scene}");
        return started ? $"Going to {remote.Name}'s race" : null;
    }
#endif

    private string TeleportToRow(int row)
    {
        var others = _remotes.Values.OrderBy(r => r.Id).ToList();
        if (row < 1 || row > others.Count)
            return "Pick another player";
        var remote = others[row - 1];
        if (!_gameNet.Covers(remote.Id))
            return $"{remote.Name} is not in the HUB with you";
        var started = PlanetJem.Multiplayer.NetSystem.TryTeleportTo(new PlanetJem.Net.PlayerSlot(remote.Id));
        Log.LogInfo($"Teleport to {remote.Name} (slot {remote.Id}): {(started ? "started" : "refused by the game")}");
        return started ? $"Teleporting to {remote.Name}" : $"Can't teleport to {remote.Name} right now";
    }

    private readonly List<(byte, string, RCC_CarControllerV3, Transform)> _plated = new();

    [HideFromIl2Cpp]
    private List<(byte, string, RCC_CarControllerV3, Transform)> PlatedOthers()
    {
        _plated.Clear();
        foreach (var remote in _remotes.Values)
        {
            if (_gameNet.Covers(remote.Id) || !remote.Shown || TagsHidden())
                continue;
            var target = remote.Car != null ? remote.Car : remote.Placeholder;
            if (target != null && target.activeInHierarchy)
                _plated.Add((remote.Id, remote.Name, remote.Car != null ? remote.Controller : null, target.transform));
        }
        return _plated;
    }

    // 2 everyone, 1 friends only, 0 nobody, like the game's own check
    [HideFromIl2Cpp]
    private bool ShowsLivery(Remote remote)
    {
        if (_modded.ShowsStandIn(remote.Id) || remote.StandIn != 0)
            return false;
        var show = GodConstant.Instance?.gameSettings?.game_otherLiveries ?? 2;
        var account = _rooms.Room?.Member(remote.Id)?.Account;
        var flags = string.IsNullOrEmpty(account) ? 0 : _rooms.Blocks.FirstOrDefault(b => b.Account == account).Flags;
        if ((flags & (Block.Player | Block.Livery)) != 0)
            return false;
        if ((flags & Block.TrustLivery) != 0 || show == 2)
            return true;
        if (show != 1 || string.IsNullOrEmpty(account))
            return false;
        foreach (var friend in _rooms.Friends.Friends)
        {
            if (friend.Account == account)
                return true;
        }
        return false;
    }

    public string FreeWalkTest(string what) => _freeWalk.Test(what, _car);

    public string WardrobeTest(string what) => Wardrobe.Test(what);

    public string PoseTest(string what) => what.StartsWith("phone_") ? PhonePose.Test(what.Substring(6)) : Poses.Test(what);

    public string GameMember(string slot)
    {
        var net = PlanetJem.Core.GameMaster.Net;
        var at = new PlanetJem.Net.PlayerSlot(byte.Parse(slot));
        var has = PlanetJem.Multiplayer.NetSystem.TryGetSlotGlobalRep(at, out var rep, out var prestige);
        var flag = net.ShownSlotFlag(at);
        return $"slot {slot}: score {net.RepScoreOfSlot(at.Value)}, rep {(has ? $"{rep} prestige {prestige}" : "unknown")}, staff {net.SlotStaff(at)}, flag {(flag != null ? flag.name : "none")}, "
            + $"creator {net.IsCreator(at)}, bet limit with them {PlanetJem.Multiplayer.NetSystem.RaceBetLimit(at)}";
    }

    public string GameVote(string what)
    {
        var net = PlanetJem.Core.GameMaster.Net;
        if (what is "yes" or "no")
            return net.CastVote(what == "yes", null) ? "cast" : "refused";
        var vote = net.CurrentVote;
        return vote == null ? "no vote"
            : $"vote {vote.Id}: {vote.Action} {net.ShownVoteTarget(vote)} (slot {vote.TargetSlot}) by slot {vote.StarterSlot}, {vote.Yes} yes {vote.No} no of {vote.Voters}, {vote.Needed} needed, "
                + $"running {vote.IsRunning}, {vote.SecondsLeft} s left, result \"{vote.Result}\", mine {vote.Mine}, can vote {vote.CanVote}";
    }

    public string TrialTest(string what) => GameTrials.Test(what);

    public string BoardTest(string what) => BoardScreen.Test(what);

    public string MapTest(string what) => MapScreen.Test(what);

    public string WardrobePageTest(string what) => WardrobeScreen.Test(what);

    public string CarPageTest(string what) => CarScreen.Test(what);

    public string RideTest(string what) => _ride.Test(what);

    public string DriftTest() => _drift.Test();

    public string GamePageTest(string what)
    {
        switch (what)
        {
            case "open":
                PlanetJem.UI.Pause.PauseOpener.RequestOnlineFriends();
                return "asked";
            case "quick":
                PlanetJem.UI.Pause.PauseOpener.RequestQuickJoin();
                return "asked";
            case "plain":
                return PlanetJem.UI.Pause.PauseController.TryOpen((PlanetJem.UI.Pause.PauseOpenMode)4) ? "opened" : "refused";
            case "state":
                return GamePage.Describe();
            case "host":
                return PlanetJem.Core.GameMaster.Net.HostOnline(8, "Test room", false, false) ? "asked" : "refused";
            case "leave":
                PlanetJem.Core.GameMaster.Net.Leave();
                return "asked";
            case "hub":
                if (_peer == null || _rooms.Me == null)
                    return "not on a server";
                _rooms.Join("");
                return "asked";
            case "friends":
                return GamePage.Friends();
            case "accept":
            case "decline":
                return GamePage.AnswerInvite(what == "accept");
            case "characters":
                return string.Join(", ", CharacterPick.Options.Select(o => $"{o.Name} = {o.Crew}:{o.Index}"));
            default:
                if (what.StartsWith("join:"))
                    return PlanetJem.Core.GameMaster.Net.JoinOnline(what.Substring(5)) ? "asked" : "refused";
                if (what.StartsWith("character:"))
                {
                    var pick = what.Split(':');
                    CharacterPick.Set(int.Parse(pick[1]), int.Parse(pick[2]), "from a test");
                    return "set";
                }
                OnlineScreen.Press(what);
                return "pressed";
        }
    }

    public string GameChat(string text)
    {
        var net = PlanetJem.Core.GameMaster.Net;
        if (text != "read")
            return net.SendChat(text.Replace('_', ' ')) ? "sent" : "refused";
        var window = net.chatWindow_;
        if (window == null)
            return $"active {net.IsChatActive}, window missing, {net.chatLines_.Count} lines, version {net.ChatVersion}";
        var can = window.CanShow(GodConstant.Instance, out var quick);
        return $"active {net.IsChatActive}, {net.chatLines_.Count} lines, version {net.ChatVersion}, window built {window.builtVersion_}, rows {window.rows_.Count}, shown {window.shown_.Count}, alpha {window.alpha_:0.00}, "
            + $"can show {can} (quick {quick}), open {window.open_}, canvas {(window.canvas_ == null ? "none" : window.canvas_.enabled ? "on" : "off")}, group {(window.group_ == null ? "none" : window.group_.alpha.ToString("0.00"))}, "
            + $"last activity {Time.realtimeSinceStartupAsDouble - window.lastActivity_:0.0} s ago, chat setting {GodConstant.Instance.gameSettings.game_chat}, object {(window.gameObject.activeInHierarchy ? "active" : "inactive")}, enabled {window.enabled}"
            + ChatLayout(window);
    }

    private static string ChatLayout(PlanetJem.Multiplayer.NetChatWindow window)
    {
        var canvas = window.canvas_;
        if (canvas == null || window.panel_ == null)
            return "";
        var camera = canvas.worldCamera;
        var corners = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Vector3>(4);
        window.panel_.GetWorldCorners(corners);
        var low = camera != null ? camera.WorldToScreenPoint(corners[0]) : corners[0];
        var high = camera != null ? camera.WorldToScreenPoint(corners[2]) : corners[2];
        var text = $", canvas mode {canvas.renderMode}, camera {(camera != null ? $"{camera.name} {(camera.isActiveAndEnabled ? "on" : "off")}, sees layer {((camera.cullingMask & (1 << canvas.gameObject.layer)) != 0)}, rect {camera.pixelRect}" : "none")}, "
            + $"layer {canvas.gameObject.layer}, scale {canvas.scaleFactor:0.00}, panel on screen {low.x:0},{low.y:0} to {high.x:0},{high.y:0} of {Screen.width}x{Screen.height}, size {window.panel_.rect.size}";
        if (window.rows_.Count > 0 && window.rows_[0].Text != null)
        {
            var row = window.rows_[0];
            text += $", first row \"{row.Text.text}\" colour {row.Text.color}, font {(row.Text.font != null ? row.Text.font.name : "none")} size {row.Text.fontSize:0.0}, {(row.Rect.gameObject.activeInHierarchy ? "active" : "inactive")}";
        }
        return text;
    }

    public string GameMap()
    {
        var players = new Il2CppSystem.Collections.Generic.List<PlanetJem.Multiplayer.NetMapPlayer>();
        PlanetJem.Multiplayer.NetSystem.GetMapPlayers(players);
        var text = $"{players.Count} on the map";
        foreach (var player in players)
            text += $" | {player.Slot.Value} {player.Name} at {player.Position}";
        return text;
    }

    // for the test rig: list, watch <slot>, switch, stop, bet <race> <slot> <stake>, menu.
    // scene <n> sends my car as if in race scene n, started/ended <slot> <route> <bet> [winner] say what a race of the game's would
    public string GameWatch(string what)
    {
        var parts = (what ?? "list").Split(' ', '_');
        switch (parts[0])
        {
            case "watch":
                return WatchRace(byte.Parse(parts[1])) ?? "not started";
            case "switch":
                return _spectate.Switch() ? "switched" : "nobody to switch to";
            case "stop":
                StopWatching();
                return "stopped";
            case "phone":
                return PhoneGamble.Test(parts[1]);
            case "tab":
                return OnlineScreen.RacesState;
            case "scene":
                GameHooks.TestRaceScene = byte.Parse(parts[1]);
                return $"my car goes out in scene {PlanetJem.Multiplayer.NetCars.SendScene()}";
            case "started":
                _rooms.GameRace(GameRaceStage.Started, byte.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]), Protocol.NoSlot);
                return "said";
            case "ended":
                _rooms.GameRace(GameRaceStage.Ended, byte.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]), byte.Parse(parts[4]));
                return "said";
            case "bet":
                _bets.Place(ushort.Parse(parts[1]), byte.Parse(parts[2]), int.Parse(parts[3]));
                return "asked";
            default:
                var now = Time.unscaledTime;
                var races = string.Join("; ", _bets.Live.Select(r => $"race {r.Id}: {r.First} vs {r.Second}, route {r.Route}, bet {r.Wager}, open {_bets.OpenLeft(r, now)} s, pools {r.FirstPool}/{r.SecondPool}, my {r.Stake} on {r.Pick}"));
                return $"{(races.Length > 0 ? races : "no races")} | wallet {Bets.Wallet} | {_spectate.Banner ?? "not watching"} | watch scene {GameHooks.WatchScene}, game says local {PlanetJem.Multiplayer.NetCars.LocalScene()} send {PlanetJem.Multiplayer.NetCars.SendScene()}";
        }
    }

    public string GameVoice(string slot) => _gameNet.Voice(byte.Parse(slot));

    public string GameTeleport(string slot) => PlanetJem.Multiplayer.NetSystem.TryTeleportTo(new PlanetJem.Net.PlayerSlot(byte.Parse(slot))) ? "started" : "refused";

    public string GameMeetspot(string id)
    {
        var scene = FindObjectOfType<drivingScene>();
        if (scene == null)
            return "not driving";
        if (id == "gate")
        {
            var pa = _teleports.FirstPa();
            if (pa == null)
                return "no PA on this map";
            _teleports.Go(pa);
            return pa.Name;
        }
        if (id.StartsWith("where"))
        {
            var entrance = scene.FindMeetspotEntrance((GodConstant.MeetSpots_All)int.Parse(id[5..]));
            var at = entrance != null ? entrance.transform.position : Vector3.zero;
            return entrance == null ? "no entrance" : string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0.00} {1:0.00} {2:0.00}", at.x, at.y, at.z);
        }
        if (id == "leave")
            scene.LeaveMeetspot();
        else
            scene.EnterMeetspot((GodConstant.MeetSpots_All)int.Parse(id));
        return "ok";
    }

    public string GameRace(string what)
    {
        switch (what)
        {
            case "targets":
                return GameHooks.Describe(PlanetJem.Multiplayer.NetSystem.RaceTargets());
            case "answer":
                PlanetJem.Multiplayer.NetSystem.AnswerRingingChallenge();
                return "answered";
            case "decline":
                PlanetJem.Multiplayer.NetSystem.DeclineRingingChallenge();
                return "declined";
            case "state":
            {
                var race = PlanetJem.Multiplayer.NetSystem.CurrentPlayerRace;
                return race == null ? $"no race, ringing {PlanetJem.Multiplayer.NetSystem.RingingChallengeName ?? "nobody"}" : $"race with {race.OtherName}, step {race.Step}, challenger {race.IsChallenger}";
            }
            default:
                return PlanetJem.Multiplayer.NetSystem.ChallengePlayer(new PlanetJem.Net.PlayerSlot(byte.Parse(what))) != null ? "challenged" : "refused";
        }
    }

    [HideFromIl2Cpp]
    private void GetGame(byte from, byte lane, byte[] data) => GetGame(from, lane, data, 0, data.Length);

    [HideFromIl2Cpp]
    private void GetGame(byte from, byte lane, byte[] data, int offset, int length)
    {
        _modded.Incoming(from, lane, data, offset, length);
        _gameNet.Receive(from, lane, data, offset, length);
    }

    private void SendGame(byte to, byte channel, byte[] data, int length)
    {
        if (_peer == null || !_welcomed)
            return;
        var state = channel == 0 && length <= Protocol.MaxGameStateBytes;
        if (!state)
            _modded.Outgoing(_car, data, length);
        _gameWriter.Reset();
        _gameWriter.Put((byte)MsgType.GamePacket);
        _gameWriter.Put(to);
        _gameWriter.Put(state ? (byte)0 : Math.Max(channel, (byte)1));
        _gameWriter.Put(data, 0, length);
        _peer.Send(_gameWriter, state ? DeliveryMethod.Unreliable : DeliveryMethod.ReliableOrdered);
    }
#endif

    private void FixedUpdate()
    {
        try
        {
            // runs before the step, so in a frame this is the older of the two states the car is drawn between
            if (_carBody != null)
                _stepVelocity = _carBody.velocity;
            var free = !InPersonalScene && !_teleports.Busy && !_maps.Busy && _maps.Current == null && GodConstant.Instance?.scene_currentType == GodConstant.Scene_currentType.FREEROAM;
            _crash.FixedTick(_car, free);
            if (!InPersonalScene)
                _hits.FixedTick(_car, _remotes.Values, _isParked);
#if GAME_ONLINE
            _drift.FixedTick(_car);
            _gameNet.FixedTick(_rooms.Room is { Collision: CollisionMode.Dynamic });
#endif
        }
        catch (Exception e)
        {
            Log.LogError(e);
        }
    }

    [HideFromIl2Cpp]
    private bool IsParked(Remote remote) => _parking.Inside && _parking.TryGetSpace(remote.Id, out _);

    private void OnDestroy() => _net?.Stop();

    private void OnApplicationQuit() => _net?.Stop();

    private void Update()
    {
        var start = _health.Start();
        _frameMs += Time.unscaledDeltaTime * 1000.0;
        try
        {
            Tick();
        }
        catch (Exception e)
        {
            Log.LogError(e);
        }
        try
        {
            EscGuard.Tick(!(_menu?.IsOpen == true || _chat?.IsTyping == true));
#if GAME_ONLINE
            OnlineOptions.Tick();
#endif
        }
        catch (Exception e)
        {
            Log.LogError(e);
        }
        _health.Stop(start);
    }

    // last, so a world shift this frame can't leave remotes a frame behind
    private void LateUpdate()
    {
        var start = _health.Start();
        try
        {
            DrawRemotes(_frameMs, RefreshOrigin());
            _walkers.Animate(_remotes.Values);
#if GAME_ONLINE
            Poses.Late(_gameNet.Avatars);
#endif
#if GAME_ONLINE
            Driver.Pose();
#endif
        }
        catch (Exception e)
        {
            Log.LogError(e);
        }
        try
        {
            DrawTraffic();
        }
        catch (Exception e)
        {
            Log.LogError(e);
        }
        _health.Stop(start);
        _health.EndFrame();
        if (_health.Due)
            LogHealth();
    }

    private void LogHealth()
    {
        if (_welcomed)
        {
            var stats = _net.Statistics;
#if GAME_ONLINE
            if (_gamePacer != null)
                Log.LogInfo($"Health: {_gamePacer.TakeSent()} car states sent on the game's pacing");
            if (_gameNet.Running)
            {
                Log.LogInfo($"Health: {_gameNet.Health()}");
                Log.LogInfo($"Health: server ping {_stats.Ping} ms, {_stats.LossPercent:0.#}% lost on the way there, links: {_gameNet.Links()}");
                Log.LogInfo($"Health: cars: {_gameNet.Cars()}");
            }
#endif
            Log.LogDebug($"Health: mod {_health.AverageMs:F2} ms a frame, worst {_health.WorstMs:F2} ms, "
                + $"{stats.BytesReceived / 1024} KB in, {stats.BytesSent / 1024} KB out, {stats.PacketLoss} lost");
            Log.LogDebug($"Health: worst frame had {_health.WorstGameGcs} game and {_health.WorstNetGcs} mod collections, heaps {_health.GameHeapMb}/{_health.NetHeapMb} MB, game collector {_health.GameCollector}");
            foreach (var remote in _remotes.Values)
            {
                var i = remote.Interp;
                var timing = PredictCars ? $"latency {i.LatencyMs:F0} ms, newest state {i.LeadMs:F0} ms old" : $"delay {i.TargetDelayMs:F0} ms";
                if (remote.Shown)
                    Log.LogDebug($"Health: {remote.Name} {timing}, ran out {i.RanOut}, pops {i.Pops}, resyncs {i.Resyncs}");
                i.ResetCounts();
            }
            stats.Reset();
        }
        _health.Reset();
    }

    private void Tick()
    {
        _net.PollEvents();
        if (_online && _peer == null && !_fatal && Time.unscaledTime >= _nextConnect)
            Connect();
        if (_peer != null && !_legacy)
            _rooms.TickPc(Host, Port);

        TickAccount();
#if GAME_ONLINE
        OnlineScreen.TestTick();
        GamePage.Tick();
        Presence.Tick();
        GameTrials.Tick();
#endif

        var now = (long)_frameMs;
        var offset = RefreshOrigin();
        RefreshPlace();
        var due = now >= _nextSendMs;
#if GAME_ONLINE
        // 192 and up are the game's race scenes
        var watched = _spectate.Riding && _spectate.Target != null ? _gameNet.SceneOf(_spectate.Target.Id) : (byte)0;
        if (watched < 192)
            watched = 0;
        if (watched != GameHooks.WatchScene)
            Log.LogInfo(watched != 0 ? $"Watch: showing race scene {watched}, my own car shows for nobody" : "Watch: back to my own scene");
        GameHooks.WatchScene = watched;
        GameHooks.Aboard = _spectate.Riding && _spectate.Passenger;
        _traffic.Watching = _spectate.Hidden;
        if (_spectate.Riding && !_battle.Active && !PauseController.IsOpen && !PhoneController.IsRaised && !_menu.IsOpen && !_chat.IsTyping && GameInput.Released(SwitchKey))
            _spectate.Switch();
        _bets.Tick();
        _battle.Tick();
        _stage.Tick(_welcomed && _rooms.Active);
        Poses.Tick();
        PhonePose.Tick();
        if (_welcomed)
            SendPose();
        PhoneGamble.Tick();
        _gameNet.Tick(Time.deltaTime);
        _spectate.Ride();
        _ride.Tick(_car, _myId, _welcomed && !InPersonalScene && !_teleports.Busy && !_maps.Busy && !_race.Busy && !_duel.Busy && !_battle.Active && !_spectate.Active
            && PlanetJem.Multiplayer.NetSystem.CurrentPlayerRace == null && GodConstant.Instance?.scene_currentType == GodConstant.Scene_currentType.FREEROAM, _menu.IsOpen || _chat.IsTyping || PhoneController.IsRaised);
        _freeWalk.Tick(_car, _ride.Asked || _teleports.Busy || _spectate.Active || _battle.Active || _battle.Covered || PlanetJem.Multiplayer.NetSystem.HiddenByRace);
        _drift.Tick(_car, _freeWalk.Out || _spectate.Active || _teleports.Busy || _maps.Busy || _race.Busy || _duel.Busy || PlanetJem.Multiplayer.NetSystem.CurrentPlayerRace != null);
        Wardrobe.Tick(_gameNet.Avatars);
        Driver.Tick(_car, _remotes, _gameNet, _freeWalk, _ride, _myId);
        if (_welcomed && _car != null && !_spectate.Active && _rooms.Active && _gamePacer != null)
        {
            due = false;
            try
            {
                // someone on my map who isn't drawn yet still gets the game's middle rate
                const double Undrawn = 300.0;
                var nearest = double.MaxValue;
                var here = _car.transform.position;
                foreach (var remote in _remotes.Values)
                    if (remote.Interp.HasData && remote.Interp.Scene == _scene)
                        nearest = Math.Min(nearest, remote.Shown && remote.LocalPosition is { } there ? Vector3.Distance(here, there) : Undrawn);
                if (_gamePacer.ShouldSend(_car, now / 1000.0, nearest == double.MaxValue ? Undrawn : nearest, nearest != double.MaxValue))
                    SendState(now, offset, true);
            }
            catch (Exception e)
            {
                _gamePacer = null;
                Log.LogError($"The game's send pacing failed, back to the mod's: {e}");
            }
        }
        else
#endif
        if (_welcomed && _car != null && !_spectate.Active && (due || _rooms.Active && now - _sentStateMs >= SendPacer.EarlyGapMs))
        {
            // stepped from last due time so frame times don't stretch the rate
            if (due)
                _nextSendMs = Math.Max(_nextSendMs + 1000 / Protocol.SendRateHz, now);
            SendState(now, offset, due);
        }
        if (_welcomed && _peer != null)
        {
            SharePing(now);
            _stats.Sample(_net.Statistics, _peer.Ping);
        }
        if (_welcomed && _car != null && now >= _nextWalkMs)
        {
            _nextWalkMs = now + WalkSendMs;
            SendWalk(now);
        }
        if (_welcomed && _car != null)
            SendModel();
#if GAME_ONLINE
        if (_welcomed && _sheet.Answer(_car, out var number, out var values))
        {
            var readAt = (uint)(long)PoseTimeMs();
            SendRace(w =>
            {
                w.Put((byte)MsgType.CarDetails);
                CarDetails.WriteAnswer(w, number, readAt, values);
            });
        }
        if (_welcomed && GameCars && _modded.Tick(_car))
        {
            foreach (var remote in _remotes.Values)
                remote.StandIn = !remote.IsBot && _modded.StandsIn(remote.Id, remote.TrueModel) ? ModdedCars.S15Key : 0;
        }
#endif
        if (_welcomed && _car != null && Time.unscaledTime >= _nextPaint)
        {
            _nextPaint = Time.unscaledTime + PaintSeconds;
            SendPaint();
            SendStats();
            SendMap();
            SendCharacter();
#if GAME_ONLINE
            SendOutfit();
            SendChatColour();
#endif
            ApplyRemotePaints();
        }
        LocalCar = _car;
        if (_welcomed && _car != null && _buildDue)
            SendBuild();
        _walkers.Tick(_parking, _scene, _remotes.Values);
        _testInput.Tick();
        var personal = InPersonalScene;
        _builds.Tick(personal);
        if (!personal)
            _builds.Watch(_remotes.Values, _race.IsRival);
#if GAME_ONLINE
        foreach (var remote in _remotes.Values)
        {
            var theirs = _gameNet.CarOf(remote.Id);
            remote.GameCar = theirs != null ? theirs.gameObject : null;
        }
#endif
        if (_welcomed)
            _liveries.Tick(_remotes.Values, personal);
        _cards.Tick(_parking, _remotes.Values);
        _lobby.Tick(_car);
        _tv.Tick();
        _teleports.Tick(_car);
        _maps.Tick(_car);
#if GAME_ONLINE
        MapScreen.Update();
        MapGps.Update();
#endif
        _call.Tick(_parking, _scene, _myId, _remotes.Values, _menu.IsOpen || _chat.IsTyping);
        _hideUi.Tick(_menu.IsOpen || _chat.IsTyping);
        if (UpdateCheck.Tick(Log))
        {
            _bar = null;
            if (_welcomed)
                _chat.AddNotice(UpdateCheck.Notice);
        }
        _statusLine.Tick(_online ? Bar() : null);
        _chat.Muted = _hideUi.Hidden;
        _doors.Tick(_car, _menu.IsOpen || _chat.IsTyping || personal || _race.Racing, _remotes.Values);
        if (_welcomed && _doors.Open != _sentDoors)
        {
            _sentDoors = _doors.Open;
            SendBlob(BlobKind.Hinges, new[] { (byte)(_sentDoors & CarDoors.All) });
        }
        _traffic.Tick();
        ShareTraffic(now, offset);
        ShareSignals(personal);
    }

    private void ShareSignals(bool personal)
    {
        var blocked = _menu.IsOpen || _chat.IsTyping;
        var signals = _signals.TickLocal(personal || _spectate.Active ? null : _car, blocked);
        if (_spectate.Active)
            signals |= Signal.Spectating;
        var free = _welcomed && !personal && !_race.Busy && !_spectate.Active && !_teleports.Busy && !_maps.Busy && !_parking.Inside
            && Time.unscaledTime >= _welcomedAt + DuelQuietSeconds && GodConstant.Instance?.scene_currentType == GodConstant.Scene_currentType.FREEROAM;
        _duel.Tick(_car, _myId, free, blocked, _peer != null ? _peer.RemoteTimeDelta : 0);
        if (!_welcomed || _peer == null)
            return;
        if (signals != _sentSignals && Time.unscaledTime >= _signalsSentAt + SignalGapSeconds)
        {
            _sentSignals = signals;
            _signalsSentAt = Time.unscaledTime;
            SendBlob(BlobKind.Signals, new[] { signals });
        }
        if (_duel.TakeBlob(out var duel))
            SendBlob(BlobKind.Duel, duel);
#if GAME_ONLINE
        if (_ride.TakeBlob(out var ride))
            SendBlob(BlobKind.Ride, ride);
#endif
        var racing = _race.Opponent;
        if (racing != _sentRace)
        {
            _sentRace = racing;
            SendRival(racing);
        }
    }

    [HideFromIl2Cpp]
    private void ShareTraffic(long now, Num.Vector3 offset)
    {
        if (!_welcomed || _peer == null)
            return;
        var flags = _shared.Flags;
#if GAME_ONLINE
        // the game shares its traffic itself there. with a host from NRMP's own sharing everyone else's traffic got switched off
        if (GameCars)
            flags = 0;
#endif
        if (flags != _sentTrafficFlags)
        {
            _sentTrafficFlags = flags;
            _writer.Reset();
            _writer.Put((byte)MsgType.TrafficHello);
            _writer.Put(flags);
            _peer.Send(_writer, DeliveryMethod.ReliableOrdered);
        }
        if (_car == null)
            return;
#if GAME_ONLINE
        if (_gameNet.Running)
            return;
#endif
        _watchers.Clear();
        foreach (var remote in _remotes.Values)
            if (remote.Interp.Scene == _scene && remote.Interp.TryLast(out var world))
                _watchers.Add(world);
        _shared.TickShare(now, _scene, offset, _watchers, _peer.GetMaxSinglePacketSize(DeliveryMethod.Unreliable) - 2);
    }

    private void DrawTraffic()
    {
#if GAME_ONLINE
        if (_gameNet.Running)
            return;
#endif
        var viewer = _car != null ? _car.transform.position : Vector3.zero;
        _shared.Draw(_frameMs, RefreshOrigin(), viewer, _scene, _car == null || InPersonalScene);
    }

    // garage, car storage and the shops in there are your own little world. everyone else waits till you're back out,
    // new joiners too, then they spawn like normal. no car yet counts, that's the loading in between
    private bool InPersonalScene =>
        !_race.Racing && (_car == null || GodConstant.Instance?.scene_currentType is GodConstant.Scene_currentType.GARAGE or GodConstant.Scene_currentType.STORAGE);

    private void ApplyCollisions()
    {
        foreach (var remote in _remotes.Values)
            if (remote.Car != null)
                RemoteCars.SetCollisions(remote.Car);
    }

    [HideFromIl2Cpp]
    private bool LocatePlayer(Remote remote, out Vector3 position, out Quaternion rotation)
    {
        position = default;
        rotation = Quaternion.identity;
        if (!remote.Interp.TrySample(_frameMs, out var world, out var sampled))
        {
#if GAME_ONLINE
            // the game's own copy of the car still knows, shown or not
            if (_gameNet.CarOf(remote.Id) is { } theirs)
            {
                position = theirs.transform.position;
                rotation = theirs.transform.rotation;
                return true;
            }
#endif
            return false;
        }
        position = ToUnity(_origin.ToLocal(world, RefreshOrigin()));
        rotation = new Quaternion(sampled.X, sampled.Y, sampled.Z, sampled.W);
        return true;
    }

    [HideFromIl2Cpp]
    private void StartBuild(Remote remote)
    {
        PaintRemote(remote);
        if (!remote.WantsBuild)
            return;
        remote.BuildOn = remote.Build;
        _builds.Start(remote);
    }

    [HideFromIl2Cpp]
    private void RemoveRemote(Remote remote)
    {
        remote.Left = true;
        RemovePlaceholder(remote);
        _cars.Forget(remote);
        _doors.Forget(remote);
        _signals.Forget(remote);
        _walkers.Forget(remote);
        _hits.Forget(remote.Id);
        _pings.Remove(remote.Id);
    }

    [HideFromIl2Cpp]
    private static byte[] ReadBuild(CarLocalCustom car)
    {
        try
        {
            var build = CarBuild.Read(car.carLocal_saveID);
            if (build != null && build.Length > Protocol.MaxBlobBytes)
            {
                Log.LogWarning($"Build of {build.Length} bytes is too big to send");
                return null;
            }
            return build;
        }
        catch (Exception e)
        {
            Log.LogWarning($"Reading the car's build failed: {e.Message}");
            return null;
        }
    }

    // comes from the save, so only on a car or place change. leaving a garage counts
    private void SendBuild()
    {
        _buildDue = false;
        var car = _car.carLocal;
        if (car == null)
            return;
        // empty for a car with no save, so nobody keeps fitting the last car's parts
        var build = ReadBuild(car) ?? Array.Empty<byte>();
        if (_sentBuild != null && build.SequenceEqual(_sentBuild))
            return;
        _sentBuild = build;
        Log.LogDebug($"Local car build, {build.Length} bytes");
        SendBlob(BlobKind.Build, build);
    }

    private void SendStats()
    {
        var god = GodConstant.Instance;
        if (god == null || _car.carLocal == null)
            return;
        try
        {
            var stats = PlayerStats.Read(god, _car.carLocal).Write();
            if (_sentStats != null && stats.SequenceEqual(_sentStats))
                return;
            _sentStats = stats;
            SendBlob(BlobKind.Stats, stats);
        }
        catch (Exception e)
        {
            Log.LogWarning($"Reading the player's stats failed: {e.Message}");
        }
    }

    private void SendMap()
    {
        var map = _maps.Current;
        var text = map != null ? $"{map.Id}\n{map.Name}\n{map.Hash}" : NoMap;
        if (text == (_sentMap ?? NoMap))
            return;
        _sentMap = text;
        SendBlob(BlobKind.Map, System.Text.Encoding.UTF8.GetBytes(text));
    }

#if GAME_ONLINE
    private void SendOutfit()
    {
        var outfit = Wardrobe.Blob();
        if (_sentOutfit != null && outfit.SequenceEqual(_sentOutfit))
            return;
        _sentOutfit = outfit;
        SendBlob(BlobKind.Outfit, outfit);
    }

    private void SendChatColour()
    {
        // waits out someone scrolling through the colours
        var settled = _chatColour == ChatBox.Picked;
        _chatColour = ChatBox.Picked;
        if (!settled || _chatColour == _sentChatColour)
            return;
        _sentChatColour = _chatColour;
        SendBlob(BlobKind.ChatColour, _chatColour > 0 ? new[] { (byte)_chatColour } : Array.Empty<byte>());
    }

    private void SendPose()
    {
        var pose = Poses.Blob();
        if (_sentPose != null && pose.SequenceEqual(_sentPose))
            return;
        _sentPose = pose;
        SendBlob(BlobKind.Pose, pose);
    }
#endif

    private void SendCharacter()
    {
        var character = Characters.Blob();
        if (_sentCharacter != null && character.SequenceEqual(_sentCharacter))
            return;
        _sentCharacter = character;
        SendBlob(BlobKind.Character, character);
    }

    [HideFromIl2Cpp]
    private void SendHit(byte target, Vector3 normal, float closing, float mass)
    {
        if (_peer != null)
            SendBlob(BlobKind.Hit, CarHits.Write(target, normal, closing, mass));
    }

    [HideFromIl2Cpp]
    private void SendBlob(BlobKind kind, byte[] blob)
    {
        _writer.Reset();
        _writer.Put((byte)MsgType.SetBlob);
        _writer.Put((byte)kind);
        _writer.Put(blob);
        _peer.Send(_writer, DeliveryMethod.ReliableOrdered);
    }

    // older mods only read the first byte
    [HideFromIl2Cpp]
    private void SendRival(byte rival) => SendBlob(BlobKind.Race, new byte[] { rival, 1 });

    private void SharePing(long now)
    {
        var ping = _peer.Ping;
        if (now < _nextPingMs || Math.Abs(ping - _sentPing) < PingShareStep)
            return;
        _nextPingMs = now + PingShareMs;
        _sentPing = ping;
        SendBlob(BlobKind.Ping, BitConverter.GetBytes((ushort)Math.Clamp(ping, 0, ushort.MaxValue)));
    }

    private void SetOnline(bool online)
    {
        if (_online == online)
            return;
        if (online)
            ReadSteam();
        _online = online;
        _fatal = false;
        _legacy = false;
        _queue = 0;
        _rulesAsked = 0;
        _ticketWork = null;
        _nextConnect = 0f;
        _tries = 0;
        if (!online)
        {
            _net.DisconnectAll();
            _status = "offline";
            _lastRoom = null;
        }
        Log.LogInfo(online ? "Going online" : "Going offline");
    }

    [HideFromIl2Cpp]
    private void SendRace(System.Action<NetDataWriter> write)
    {
        if (_peer == null)
            return;
        _writer.Reset();
        write(_writer);
        _peer.Send(_writer, DeliveryMethod.ReliableOrdered);
    }

    [HideFromIl2Cpp]
    private void SendModel()
    {
        var origin = _car.carLocal != null ? _car.carLocal.carOrigin : null;
        if (origin == null)
            return;
        var signature = CarKey.Signature(origin);
        if (signature == _sentCar)
            return;
        _sentCar = signature;
        var model = CarKey.Of(origin);
        Log.LogDebug($"Local car model {origin.modelType} ({model})");
        _writer.Reset();
        _writer.Put((byte)MsgType.SetCar);
        _writer.Put(model);
        _peer.Send(_writer, DeliveryMethod.ReliableOrdered);
    }

    [HideFromIl2Cpp]
    private void SendWalk(long now)
    {
        if (!_parking.TryReadWalker(out var position, out var yaw))
            return;
        // standing still just has to keep showing up
        var still = (position - _walkSent).sqrMagnitude < WalkMoveMetres * WalkMoveMetres && yaw == _walkYawSent;
        if (still && now - _walkSentMs < WalkHeartbeatMs)
            return;
        _walkSentMs = now;
        _walkSent = position;
        _walkYawSent = yaw;
        _writer.Reset();
        _writer.Put((byte)MsgType.Walk);
        new WalkState { Scene = _scene, Position = ToNum(position), Yaw = yaw }.Write(_writer);
        _peer.Send(_writer, DeliveryMethod.Sequenced);
    }

    [HideFromIl2Cpp]
    private void SendPaint()
    {
        if (_car.carLocal == null)
            return;
#if URP
        var finish = CarPaint.ReadFinish(_car.carLocal);
        if (_sentFinish == null || !finish.SequenceEqual(_sentFinish))
        {
            _sentFinish = finish;
            SendBlob(BlobKind.Finish, finish);
        }
#endif
        var paint = CarPaint.Read(_car.carLocal);
        if (_sentPaint != null && (paint.SequenceEqual(_sentPaint) || Time.unscaledTime < _paintSentAt + PaintGapSeconds))
            return;
        _sentPaint = paint;
        _paintSentAt = Time.unscaledTime;
        Log.LogDebug($"Local car paint {_car.carLocal.carPaint?.main_colour}");
        _writer.Reset();
        _writer.Put((byte)MsgType.SetPaint);
        _writer.Put(paint);
        _peer.Send(_writer, DeliveryMethod.ReliableOrdered);
    }

    // compare against the car itself. new car or the game loading stock colours gets painted again
    [HideFromIl2Cpp]
    private void ApplyRemotePaints()
    {
        foreach (var remote in _remotes.Values)
            PaintRemote(remote);
    }

    [HideFromIl2Cpp]
    private void PaintRemote(Remote remote)
    {
        var god = GodConstant.Instance;
        if (god == null || remote.Paint == null || remote.Car == null)
            return;
        var car = remote.Controller != null ? remote.Controller.carLocal : null;
        if (car == null)
            return;
        var now = CarPaint.Read(car);
        var same = remote.PaintedCar == remote.Car && ReferenceEquals(remote.PaintedFrom, remote.Paint)
            && ReferenceEquals(remote.PaintedFinish, remote.Finish);
        if (same && remote.PaintedRead != null && now.SequenceEqual(remote.PaintedRead))
            return;
        if (remote.PaintedCar == remote.Car && Time.unscaledTime < remote.RepaintAt && ReferenceEquals(remote.PaintedFinish, remote.Finish))
            return;
        try
        {
            CarPaint.Apply(god, car, remote.Paint, remote.Finish);
        }
        catch (System.Exception e)
        {
            Log.LogWarning($"Could not paint {remote.Name}'s car: {e.Message}");
            remote.Paint = null;
            return;
        }
        remote.PaintedCar = remote.Car;
        remote.PaintedFrom = remote.Paint;
        remote.PaintedFinish = remote.Finish;
        remote.RepaintAt = Time.unscaledTime + PaintGapSeconds;
        remote.PaintedRead = CarPaint.Read(car);
        remote.LiveryCar = null;
        Log.LogDebug($"Painted {remote.Name}'s car {car.carPaint?.main_colour}{(same ? ", the game had changed it" : "")}{(remote.PaintedRead.SequenceEqual(remote.Paint) ? "" : ", reads back different")}");
    }

    private void SendChat(string text)
    {
        if (text == AgreeCommand && _rulesAsked != 0)
        {
            Plugin.AgreeRules($"{Host}:{Port}", _rulesAsked);
            _rulesAsked = 0;
            _fatal = false;
            _nextConnect = 0f;
            return;
        }
        if (!_welcomed)
        {
            if (text.StartsWith("/"))
                _rooms.Command(text);
            return;
        }
        if (text.StartsWith("/"))
        {
            if (!text.StartsWith(CrewChatCommand) && _rooms.Command(text))
                return;
            SendCommand(text);
            return;
        }
        _writer.Reset();
        _writer.Put((byte)MsgType.Chat);
        _writer.Put(text);
        _peer.Send(_writer, DeliveryMethod.ReliableOrdered);
        // a server with rooms sends my line back numbered, or tells me i'm muted
        if (!_rooms.Active)
            _chat.Add(PlayerStats.OwnTag(_myName), PlayerStats.OwnCrew, _myId, _myAvatar, _myHasPicture, text);
    }

    [HideFromIl2Cpp]
    private void ShowLine(ChatEntry line)
    {
        var text = SafeText.Clean(line.Text, Protocol.MaxChatLength, true);
        if (line.System)
            _chat.AddNotice(text);
        else if (_looks.Remove(line.Id, out var past))
        {
            var name = SafeText.Clean(line.Name, Protocol.MaxNameLength);
            var crew = SafeText.Clean(past.Look.Crew, Protocol.MaxCrewLength);
            var pick = line.Name == _myName ? ChatBox.Picked : _remotes.Values.FirstOrDefault(r => r.Name == line.Name)?.ChatColour ?? 0;
            _chat.AddPast(line.Id, crew.Length > 0 ? $"[{crew}] {name}" : name, crew, past.Look.Slot, line.Staff, pick, past.Picture ?? Avatars.Initial(name), past.Picture != null, text);
        }
        else if (line.Slot == _myId && line.Name == _myName)
            _chat.AddSaid(line.Id, PlayerStats.OwnTag(_myName), PlayerStats.OwnCrew, _myId, _myAvatar, _myHasPicture, text);
        // the room's earlier lines can be from someone who left, their slot may be someone else's by now
        else if (_remotes.TryGetValue(line.Slot, out var speaker) && speaker.Name == line.Name)
            _chat.AddSaid(line.Id, speaker.Tag, speaker.Crew, line.Slot, speaker.Avatar, speaker.HasPicture, text);
        else
            _chat.AddPast(line.Id, SafeText.Clean(line.Name, Protocol.MaxNameLength), "", line.Slot, line.Staff, 0, null, false, text);
    }

    [HideFromIl2Cpp]
    private Remote FindPlayer(string who)
    {
        who = who.Trim();
        return _remotes.Values.FirstOrDefault(r => r.Name.Equals(who, StringComparison.OrdinalIgnoreCase))
            ?? _remotes.Values.FirstOrDefault(r => who.Length >= 3 && r.Name.StartsWith(who, StringComparison.OrdinalIgnoreCase));
    }

    private void TickAccount()
    {
        if (Account.Tick(Time.unscaledTime, text => _chat.AddNotice(text)) && _online)
        {
            // joins again so the server sees the account
            _net.DisconnectAll();
            _fatal = false;
            _nextConnect = 0f;
        }
        if (_rooms.TakeRedirect(out var host, out var port) && port is > 0 and <= 65535)
        {
            _chat.AddNotice($"This server is sending everyone to {SafeText.Clean(host, 64)}:{port}");
            JoinServer(host, port, "");
        }
        if (_welcomed)
            _rooms.TickGuest(Host, Port);
        if (!_welcomed || !_rooms.Active || !Account.SignedIn)
            return;
        if (_refreshWork is { IsCompleted: true })
        {
            if (_refreshWork.Result.Length > 0)
                _rooms.SignIn(_refreshWork.Result);
            _refreshWork = null;
        }
        if (_refreshWork != null || Time.unscaledTime - _ticketAt < TicketRefreshSeconds)
            return;
        _ticketAt = Time.unscaledTime;
        _refreshWork = Account.Ticket(Host, Port);
    }

    private void SendCommand(string text)
    {
        if (!text.StartsWith(CrewChatCommand))
        {
            _chat.AddNotice(_rooms.Active ? $"Unknown command, /help lists them and {CrewChatCommand}message talks to your crew" : $"Unknown command, {CrewChatCommand}message talks to your crew");
            return;
        }
        var said = text.Substring(CrewChatCommand.Length).Trim();
        if (said.Length == 0)
            return;
        _writer.Reset();
        _writer.Put((byte)MsgType.CrewChat);
        _writer.Put(said);
        _peer.Send(_writer, DeliveryMethod.ReliableOrdered);
        _chat.AddCrew(_myName, _myAvatar, _myHasPicture, said);
    }

    [HideFromIl2Cpp]
    private void SendCrewCommand(CrewAction action, string text, byte slot)
    {
        if (!_welcomed)
            return;
        _writer.Reset();
        _writer.Put((byte)MsgType.CrewCommand);
        _writer.Put((byte)action);
        _writer.Put(text);
        _writer.Put(slot);
        _peer.Send(_writer, DeliveryMethod.ReliableOrdered);
    }

    private void Identify()
    {
        _writer.Reset();
        _writer.Put((byte)MsgType.Identify);
        _writer.Put(_steamId);
        // an older server has no nonce and reads the steam id only
        if (PcKey.Sign(_steamId, _nonce) is { } signed)
        {
            Wire.PutBytes(_writer, signed.Key);
            Wire.PutBytes(_writer, signed.Signature);
        }
        _peer.Send(_writer, DeliveryMethod.ReliableOrdered);
    }

    // needs steam for the name and pic
    private bool ReadSteam()
    {
        var steam = Steam.Read();
        if (steam == null)
        {
            Log.LogWarning("Steam isn't running or not logged in");
            return false;
        }
        _steamName = steam.Name;
        _steamId = steam.Id;
        var png = Avatars.Read(steam.AvatarFile);
        var picture = Avatars.Decode(png);
        _myPng = picture != null ? png : null;
        _myAvatar = picture;
        _myHasPicture = picture != null;
        Log.LogInfo($"Steam account {steam.Name}{(_myHasPicture ? "" : ", no picture")}");
        return true;
    }

    private void SendPicture()
    {
        if (!_welcomed || _myPng == null)
            return;
        _writer.Reset();
        _writer.Put((byte)MsgType.SetAvatar);
        _writer.Put(_myPng);
        _peer.Send(_writer, DeliveryMethod.ReliableOrdered);
    }

    private void AskStatus() => AskStatus(Host, Port);

    private void AskStatus(string host, int port)
    {
        if (string.IsNullOrEmpty(host))
            return;
        var w = new NetDataWriter();
        ServerStatus.WriteAsk(w);
        _net.SendUnconnectedMessage(w, host, port);
    }

    private void JoinServer(string host, int port, string password)
    {
        SetOnline(false);
        Plugin.SaveServer(host, port, password);
        SetOnline(true);
    }

    private void Connect()
    {
        var ticket = "";
        if (!_legacy && Account.SignedIn)
        {
            // a ticket is made out to one server and only lasts a couple of minutes, so it's asked for right before joining
            if (_ticketWork == null)
            {
                _ticketWork = Account.Ticket(Host, Port);
                _ticketAsked = Time.unscaledTime;
            }
            if (!_ticketWork.IsCompleted)
            {
                _status = Time.unscaledTime - _ticketAsked > SlowTicketSeconds ? "signing in, the website is slow to answer" : "signing in";
                return;
            }
            ticket = _ticketWork.Result;
            _ticketWork = null;
            _ticketAt = Time.unscaledTime;
        }
        _nextConnect = Time.unscaledTime + ReconnectSeconds;
        var w = new NetDataWriter();
        var hello = new ConnectRequest { ProtocolVersion = _legacy ? LegacyVersion : Protocol.Version, JoinKey = JoinKey, Name = _steamName };
#if GAME_ONLINE
        // the game's own online name, the one its ONLINE page asks for. two test games share one save, they keep their own
        var chosen = Environment.GetEnvironmentVariable("NRMP_TEST") == null ? PlanetJem.Multiplayer.NetPlayerName.Current : null;
        if (!string.IsNullOrWhiteSpace(chosen))
            hello.Name = chosen;
        Log.LogInfo($"Joining as {hello.Name}{(hello.Name == _steamName ? ", the Steam name" : ", the game's online name")}");
#endif
        if (!_legacy)
        {
            hello.HasExtras = true;
            hello.Room = "";
#if GAME_ONLINE
            // lands on the room window like the game's own online does. after a drop it's straight back to the room it was in
            hello.Browse = _lastRoom == null;
            hello.Room = _lastRoom ?? "";
#endif
#if GAME_ONLINE
            // the flag picked in the game's own settings
            hello.Flag = PlanetJem.Multiplayer.NetPlayerFlag.Sent ?? "";
#else
            hello.Flag = "";
#endif
            hello.Ticket = ticket;
            hello.Mod = Plugin.Version;
            hello.Queue = _queue;
            hello.Terms = Plugin.RulesAgreed($"{Host}:{Port}");
#if GAME_ONLINE
            hello.Native = GameCars;
#endif
        }
        hello.Write(w);
        _status = $"connecting to {Host}:{Port}";
        if (_tries++ == 0)
            Log.LogInfo($"Connecting to {Host}:{Port}");
        _peer = _net.Connect(Host, Port, w);
    }

    [HideFromIl2Cpp]
    private Num.Vector3 RefreshOrigin()
    {
        var manager = FloatingOriginManager.Instance;
        if (manager == null)
        {
            _car = null;
            _carBody = null;
            return default;
        }

        var car = manager.PlayerCar ?? GodConstant.Instance?.playerCar;
        if (car == null)
        {
            _car = null;
            _carBody = null;
            return ToNum(manager.AccumulatedOriginOffset);
        }
        if (_car == null || _car.Pointer != car.Pointer)
        {
            _car = car;
            _carBody = car.GetComponent<Rigidbody>();
            _buildDue = true;
            UpdateScene();
            Log.LogDebug($"Local car found in scene {_sceneName}");
            // only a log, must never block picking up the car
            try
            {
                CarCatalog.LogOnce(Log);
                CarCatalog.LogDealers(Log, _sceneName);
            }
            catch (System.Exception e)
            {
                Log.LogWarning($"Car catalog log failed: {e.Message}");
            }
        }

        return ToNum(manager.AccumulatedOriginOffset);
    }

    // a parking stop sits inside the map scene, so it gets its own place on the wire
    private void RefreshPlace()
    {
        var god = GodConstant.Instance;
        if (god != null && (god.scene_currentType != _lastSceneType || god.player_currentMeetspot != _lastStop))
            UpdateScene();
        if (!_welcomed || _car == null)
            return;
        _here.Clear();
        foreach (var remote in _remotes.Values)
            if (remote.Interp.HasData && remote.Interp.Scene == _scene)
                _here.Add(remote.Id);
        _parking.Tick(_myId, _car, _here);
        _parking.LogEnterCarState(_car);
    }

    // the chat box only shows on a server
    private void Tell(string text)
    {
        _chat.AddNotice(text);
        if (_welcomed)
            return;
        _soloNotice = text;
        _soloNoticeUntil = Time.unscaledTime + SoloNoticeSeconds;
    }

    private void UpdateScene()
    {
        var god = GodConstant.Instance;
        _lastSceneType = god != null ? god.scene_currentType : default;
        _lastStop = god != null ? god.player_currentMeetspot : default;
        var map = _maps?.Current;
        var scene = map != null ? map.SceneName : _lastSceneType == GodConstant.Scene_currentType.MEETSPOT ? _lastStop.ToString() : SceneManager.GetActiveScene().name;
        if (scene == _sceneName)
            return;
        _sceneName = scene;
        _scene = SceneId.FromName(scene);
        _cars?.ClearFailures();
        _buildDue = true;
        Log.LogInfo($"Now playing in {scene}");
    }

    [HideFromIl2Cpp]
    private void SendState(long now, Num.Vector3 offset, bool due)
    {
        var t = _car.transform;
        var rotation = t.rotation;
        // the other side only makes noise once this goes true
        if (_car.engineRunning != _engineOn)
        {
            _engineOn = _car.engineRunning;
            Log.LogDebug($"My engine running {_engineOn}, {_car.engineRPM:0} rpm");
        }
        var poseMs = PoseTimeMs();
        var stamp = Math.Floor(poseMs);
        var velocity = ToNum(PoseVelocity());
        var state = new CarState
        {
            TimeMs = (uint)(long)stamp,
            Scene = _scene,
            // the stamp is whole ms, the pose isn't. at 300 km/h the cut off part is up to 8 cm, moved back so pose and stamp agree
            Position = _origin.ToWorld(ToNum(t.position), offset) - velocity * (float)((poseMs - stamp) / 1000),
            Rotation = new Num.Quaternion(rotation.x, rotation.y, rotation.z, rotation.w),
            Velocity = velocity,
            Rpm = _car.engineRunning ? (ushort)Mathf.Clamp(_car.engineRPM, 0f, ushort.MaxValue) : (ushort)0,
            Gas = (byte)(Mathf.Clamp01(_car.gasInput) * 255f),
            Gear = CarState.PackGear(_car.currentGear, _car.direction < 0),
        };
        RemoteWheels.Fill(ref state, _car);
        state.Smoke |= RemoteLights.Pack(_car);
        if (PlayerCollisions.Value)
            state.Smoke |= CarState.SolidBit;
        if (_carBody != null)
            state.AngularVelocity = ToNum(_carBody.angularVelocity);
        state.Brake = (byte)(Mathf.Clamp01(_car.brakeInput) * 255f);
        if (!due && !_pacer.Diverged(state))
            return;
        if (!_pacer.ShouldSend(state, now))
            return;
        _pacer.Sent(state);
        _sentStateMs = now;
        _writer.Reset();
        _writer.Put((byte)MsgType.CarState);
        state.Write(_writer);
        state.WriteDrive(_writer);
        if (_rooms.Active)
        {
            state.Sequence = ++_sequence;
            state.Flags = (_car.handbrakeInput > 0.1f ? CarState.HandbrakeFlag : 0) | (_car.engineRunning ? CarState.EngineFlag : 0);
            state.WriteMotion(_writer);
        }
        _peer.Send(_writer, DeliveryMethod.Sequenced);
        // litenetlib only flushes every 15 ms by itself, a different wait for every state
        _net.TriggerUpdate();
    }

    // a car's transform is from earlier than this frame, by a different amount every frame. stamping it with frame time shakes it on other screens
    private double PoseTimeMs()
    {
        if (_carBody == null || _carBody.interpolation == RigidbodyInterpolation.Extrapolate)
            return _frameMs;
        var behind = _carBody.interpolation == RigidbodyInterpolation.Interpolate
            ? Time.fixedDeltaTime
            : Time.time - Time.fixedTime;
        return _frameMs - behind * 1000.0;
    }

    // the body is already a step past the pose an interpolated car is drawn at
    private Vector3 PoseVelocity()
    {
        if (_carBody == null)
            return default;
        var velocity = _carBody.velocity;
        return _carBody.interpolation == RigidbodyInterpolation.Interpolate
            ? Vector3.Lerp(_stepVelocity, velocity, (Time.time - Time.fixedTime) / Time.fixedDeltaTime)
            : velocity;
    }

    [HideFromIl2Cpp]
    private void DrawRemotes(double now, Num.Vector3 offset)
    {
        var personal = InPersonalScene;
        var ping = _peer != null ? _peer.Ping : 0;
        foreach (var remote in _remotes.Values)
        {
            remote.Interp.Predict = PredictCars;
            // older clients don't share theirs, mine is the best guess
            remote.Interp.LatencyMs = ping + (_pings.TryGetValue(remote.Id, out var theirs) ? theirs : ping);
            var visible =!personal && remote.Interp.HasData && (remote.Interp.Scene == _scene || _race.IsRival(remote) || _spectate.Watches(remote))
                && (_car != null || _race.IsRival(remote)) && _race.Shows(remote) && !remote.Spectating && Near(remote, now, offset);
#if GAME_ONLINE
            visible &= !_gameNet.Covers(remote.Id);
#endif
            remote.Shown = visible;
            if (visible && SpawnRealCars && remote.NeedsSpawn)
                _cars.Request(remote);

            var hasCar = remote.Car != null;
            if (remote.Placeholder == null)
            {
                if (!visible || hasCar)
                    continue;
                remote.Placeholder = CreatePlaceholder(remote.Name);
            }
            SetActive(remote.Placeholder, visible && !hasCar);
            if (hasCar)
                SetActive(remote.Car, visible);
            if (!visible)
                continue;
            var t = (hasCar ? remote.Car : remote.Placeholder).transform;
            if (_parking.Inside && _parking.TryGetSpace(remote.Id, out var space))
            {
                ParkRemote(remote, t, space);
                continue;
            }
#if GAME_ONLINE
            if (!remote.Game.TrySample(now / 1000.0, out var world, out var rotation))
                continue;
#else
            if (!remote.Interp.TrySample(now, out var world, out var rotation))
                continue;
#endif
            // true world back to my shifted frame every frame, so no shift handler needed
            remote.LocalPosition = ToUnity(_origin.ToLocal(world, offset));
            t.SetPositionAndRotation(remote.LocalPosition.Value, new Quaternion(rotation.X, rotation.Y, rotation.Z, rotation.W));
        }
        _cars.Tick(_car, _car != null ? _car.transform.position : default, personal || _builds.Busy, _parking.CurrentSpot);
        _race.Tick();
        _entries.Tick(_race.Racing);
        _picker.Tick();
        if (_car != null && !personal)
        {
            _sound.Tick(_remotes.Values, _car.transform.position);
            _wheels.Tick(_remotes.Values, _car.transform.position);
        }
        if (!personal)
            _lights.Tick(_remotes.Values);
        _signals.TickRemotes(_remotes.Values);
        _spectate.Follow(_car);
        if (_menu != null)
        {
            _menu.Ping = _peer != null ? _peer.Ping : -1;
        }
    }

    [HideFromIl2Cpp]
    private bool Near(Remote remote, double now, Num.Vector3 offset)
    {
        if (_car == null || _race.IsRival(remote) || _parking.Inside || _spectate.Watches(remote))
            return true;
        if (!remote.Interp.TryLast(out var world))
            return true;
        var range = remote.Car != null && remote.Car.activeSelf ? UnloadMetres : LoadMetres;
        return Vector3.Distance(ToUnity(_origin.ToLocal(world, offset)), _car.transform.position) < range;
    }

    // set down again now and then, ground under a space can stream in after the car
    [HideFromIl2Cpp]
    private void ParkRemote(Remote remote, Transform t, Transform space)
    {
        var controller = remote.Controller;
        if (controller == null)
        {
            remote.LocalPosition = space.position;
            t.SetPositionAndRotation(space.position, space.rotation);
            return;
        }
        if (Time.unscaledTime >= remote.NextRest)
        {
            remote.NextRest = Time.unscaledTime + RestSeconds;
            _parking.Rest(controller, space);
            remote.RestOffset = t.position - space.position;
            if (!remote.RestLogged)
            {
                remote.RestLogged = true;
                Log.LogDebug($"{remote.Name} rests at height {t.position.y}, space height {space.position.y}");
            }
        }
        // relative to the space, world shifts between visits
        remote.LocalPosition = space.position + remote.RestOffset;
        t.SetPositionAndRotation(remote.LocalPosition.Value, space.rotation);
    }

    private static void SetActive(GameObject target, bool active)
    {
        if (target != null && target.activeSelf != active)
            target.SetActive(active);
    }
    [HideFromIl2Cpp]
    private GameObject CreatePlaceholder(string name)
    {
        var box = GameObject.CreatePrimitive(PrimitiveType.Cube);
        box.name = $"NRMP remote {name}";
        var collider = box.GetComponent<Collider>();
        if (collider != null)
            Destroy(collider);
        var renderer = box.GetComponent<MeshRenderer>();
        var material = PlaceholderMaterial();
        if (material != null)
            renderer.sharedMaterial = material;
        renderer.shadowCastingMode = ShadowCastingMode.Off;
        renderer.receiveShadows = false;
        box.transform.localScale = new Vector3(1.9f, 1.3f, 4.5f);
        DontDestroyOnLoad(box);
        return box;
    }

    // primitive's default Standard material goes blown out white noise here. use a simple built-in shader or something the game's drawing
    [HideFromIl2Cpp]
    private Material PlaceholderMaterial()
    {
        if (_placeholderMaterial != null)
            return _placeholderMaterial;
        foreach (var name in PlaceholderShaders)
        {
            var shader = Shader.Find(name);
            if (shader == null || !shader.isSupported)
                continue;
            Log.LogDebug($"Placeholder shader: {name}");
            _placeholderMaterial = new Material(shader) { color = PlaceholderColor };
            return _placeholderMaterial;
        }
        var carRenderer = _car != null ? _car.GetComponentInChildren<MeshRenderer>() : null;
        if (carRenderer != null)
        {
            Log.LogDebug($"Placeholder uses car material {carRenderer.sharedMaterial?.name}");
            _placeholderMaterial = carRenderer.sharedMaterial;
        }
        else
        {
            Log.LogWarning("No placeholder material found");
        }
        return _placeholderMaterial;
    }

    private string Bar()
    {
        var players = _remotes.Count + (_welcomed ? 1 : 0);
        if (_bar == null || players != _barPlayers || !ReferenceEquals(_status, _barStatus))
        {
            _barStatus = _status;
            _barPlayers = players;
            var update = UpdateCheck.Newer == null ? "" : $"update {UpdateCheck.Newer} is out, {UpdateCheck.Page}   ";
            _bar = $"NRMP   {_status}   players {players}   {update}Unofficial fan mod, not affiliated with PlanetJem".ToUpperInvariant();
        }
        return _bar;
    }

    private void OnGUI()
    {
        var start = _health.Start();
        Gui();
        _health.Stop(start);
    }

    private void Gui()
    {
        try
        {
            EscGuard.OnEvent(Event.current);
            if (Event.current.type == EventType.KeyDown && Event.current.keyCode == KeyCode.Escape
                && _menu?.IsOpen != true && _chat?.IsTyping != true && !EscGuard.Holding)
                _race?.OnEscape();
            if (Event.current.type == EventType.KeyDown)
                _hideUi?.OnKey(Event.current.keyCode, _menu?.IsOpen == true || _chat?.IsTyping == true);
            if (Event.current.type == EventType.KeyDown)
                _doors?.OnKey(Event.current);
            if (Event.current.type == EventType.KeyDown && _menu?.IsOpen != true && _chat?.IsTyping != true)
                _call?.OnKey(Event.current.keyCode);
            // turned away over the rules or an account, the answer gets typed in chat
            _chat?.Draw(_welcomed || _online && _fatal, _menu?.IsOpen == true);
            _menu?.Draw(_welcomed, _chat?.IsTyping == true, _myName, _myAvatar, _myHasPicture, _remotes.Values, _car);

            if (Event.current.type != EventType.Repaint || _hideUi?.Hidden == true)
                return;
            // only when the game's version text wasn't there to copy
            if (_online && !_statusLine.Shown)
            {
                var bar = Bar();
                if (_barContent == null || !ReferenceEquals(_barDrawn, bar))
                {
                    _barDrawn = bar;
                    _barContent = new GUIContent(bar);
                    _barWidth = GUI.skin.label.CalcSize(_barContent).x + 8f;
                }
                var color = GUI.color;
                GUI.color = new Color(1f, 1f, 1f, 0.5f);
                GUI.Label(new Rect((Screen.width - _barWidth) / 2f, Screen.height - 56, _barWidth, 24), _barContent);
                GUI.color = color;
            }
            Hud.Banner(_duel?.Banner, 0);
            if (Time.unscaledTime < _soloNoticeUntil)
                Hud.Banner(_soloNotice, 1);
#if GAME_ONLINE
            if (_menu?.IsOpen != true && !TagsHidden())
                _drift?.Draw();
            Hud.Banner(_ride?.Banner, 0);
            Hud.Banner(_battle?.Banner, 0);
            _battle?.Draw();
            _spectate?.Draw(!PauseController.IsOpen && !PhoneController.IsRaised, _battle?.Active != true);
#endif
#if GAME_ONLINE
            if (_battle?.Active != true)
#endif
            Hud.Banner(_spectate?.Banner, 0, Screen.height * WatchBannerAt);
            var camera = Camera.main;
#if GAME_ONLINE
            if (_battle?.Covered == true)
                return;
#endif
            if (camera == null || _menu?.IsOpen == true || TagsHidden())
                return;
#if GAME_ONLINE
            // the game says who gets a name while its netcode runs, and draws the plate itself unless NRMP's tags are on
            if (_gameNet.Running)
            {
                if (GameHooks.NrmpTags.Value && Time.frameCount - GameHooks.TagsFrame <= 1)
                    foreach (var tag in GameHooks.Tags)
                        if (_remotes.TryGetValue(tag.Slot, out var tagged))
                            DrawTag(camera, tag.At + Vector3.up * (tag.OnFoot ? WalkerTagHeight : NameTagHeight), tagged,
                                tag.Staff == (byte)Staff.Admin ? ChatBox.AdminColor : tag.Staff == (byte)Staff.Moderator ? ChatBox.ModeratorColor : null,
                                TagNote(tag.Meetspot ? "PA" : tag.TimeTrial ? "TIME TRIAL" : tag.Ghost == PlanetJem.Multiplayer.NamePlateGhost.Temporary ? "GHOST" : tag.Ghost != PlanetJem.Multiplayer.NamePlateGhost.None ? "NO CONTACT" : null));
                return;
            }
#endif
            foreach (var remote in _remotes.Values)
            {
                if (!remote.Shown)
                    continue;
                var target = remote.Car != null ? remote.Car : remote.Placeholder;
                if (RemoteWalkers.TryGetTag(remote, out var head))
                    DrawTag(camera, head, remote);
                else if (target != null && target.activeSelf)
                    DrawTag(camera, target.transform.position + Vector3.up * NameTagHeight, remote);
            }
        }
        catch (Exception e)
        {
            if (_labelErrorLogged)
                return;
            _labelErrorLogged = true;
            Log.LogError(e);
        }
    }

    // OnGUI draws over loading screens
    private bool TagsHidden()
    {
        if (TagsBlockedNow())
        {
            _tagsBackAt = Time.unscaledTime + TagSettleSeconds;
            return true;
        }
        return Time.unscaledTime < _tagsBackAt;
    }

    private bool TagsBlockedNow()
    {
        if (InPersonalScene)
            return true;
        var god = GodConstant.Instance;
        if (god == null)
            return true;
        if (god.loading_StayInLoadingScreen || god.cinematic_playing || god.gameIsPaused)
            return true;
        var ui = god.UI_Data;
        return ui != null && (ui.loading_fadingToBlack || ui.loading_screenIsBlack);
    }

    private readonly Dictionary<string, GUIContent> _tagNotes = new();

    [HideFromIl2Cpp]
    private GUIContent TagNote(string text)
    {
        if (text == null)
            return null;
        if (!_tagNotes.TryGetValue(text, out var note))
            _tagNotes[text] = note = new GUIContent(text);
        return note;
    }

    [HideFromIl2Cpp]
    private void DrawTag(Camera camera, Vector3 position, Remote remote, Color? name = null, GUIContent note = null)
    {
        var p = camera.WorldToScreenPoint(position);
        if (p.z <= 0)
            return;
        var distance = Vector3.Distance(camera.transform.position, position);
        if (_car != null)
            distance = Mathf.Max(distance, Vector3.Distance(_car.transform.position, position) - NameTagHeight);
        if (distance >= NameLabelRange)
            return;
        var fade = Mathf.Clamp01((NameLabelRange - distance) / (NameLabelRange - NameFadeStart));
        var scale = Mathf.Lerp(1.1f, 0.8f, distance / NameLabelRange);
        var pixel = NamePixelNear + Mathf.FloorToInt(Mathf.Clamp01((distance - NamePixelStart) / (NameLabelRange - NamePixelStart)) * NamePixelSteps);
        Avatars.DrawTag(new Vector2(p.x, Screen.height - p.y), remote, fade, scale, pixel, name, note);
    }

    private void ClearRemotes()
    {
        foreach (var remote in _remotes.Values)
            RemoveRemote(remote);
        _remotes.Clear();
    }

    [HideFromIl2Cpp]
    private static void RemovePlaceholder(Remote remote)
    {
        if (remote.Placeholder != null)
            Destroy(remote.Placeholder);
    }

    [HideFromIl2Cpp]
    private static Num.Vector3 ToNum(Vector3 v) => new(v.x, v.y, v.z);

    [HideFromIl2Cpp]
    private static Vector3 ToUnity(Num.Vector3 v) => new(v.X, v.Y, v.Z);

    // outside the injected class, Il2CppInterop can't expose LiteNetLib's interface there
    private sealed class Listener : INetEventListener
    {
        private readonly NetBehaviour _owner;
        private readonly HashSet<MsgType> _complained = new();

        public Listener(NetBehaviour owner) => _owner = owner;

        public void OnPeerConnected(NetPeer peer) => _owner._status = "connected, waiting for welcome";

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo info)
        {
            if (info.Reason is DisconnectReason.ConnectionRejected or DisconnectReason.RemoteConnectionClose && info.AdditionalData.AvailableBytes > 0)
            {
                var reason = (RejectReason)info.AdditionalData.GetByte();
                if (Retry(reason, info.AdditionalData))
                {
                    _owner._peer = null;
                    return;
                }
                _owner._status = $"rejected: {reason}";
                _owner._fatal = true;
                _owner._refusedFor = reason;
                Log.LogError($"Server rejected us: {reason}");
                var why = reason switch
                {
                    RejectReason.VotedOut => "The room voted you out",
                    RejectReason.VoteBanned => "The room voted to keep you out",
                    RejectReason.RoomClosed => "That room closed",
                    RejectReason.AccountNeeded => "This server only takes players signed in with an NRMP account. Type /link to sign in, then go online again",
                    RejectReason.BadTicket => "The server couldn't check your account. Go online again, and if it keeps happening sign in again with /link",
                    RejectReason.TermsNeeded => Rules(info.AdditionalData),
                    RejectReason.VersionMismatch => UpdateCheck.Newer != null ? UpdateCheck.Notice : "Your NRMP version doesn't match the server, update the mod",
                    RejectReason.ServerFull => "The server is full, try again later",
                    RejectReason.WrongKey => "Wrong password for this server",
                    RejectReason.NoRole => "Your Discord account doesn't have the player role, ask in the NRMP Discord",
                    RejectReason.Banned => "You're banned from this server",
                    RejectReason.Replaced => "Another game joined with your account, so this one went offline. Go online again to take it back",
                    RejectReason.Kicked => "You were kicked, so this game went offline. Go online again to rejoin",
                    _ => null,
                };
                _owner._problem = why;
                if (why != null)
                    _owner._chat?.AddNotice(why);
            }
            else
            {
                if (_owner._online)
                    _owner._status = $"disconnected: {info.Reason}";
                Complain(info.Reason);
            }
            _owner._peer = null;
            _owner._welcomed = false;
            _owner._rooms.Reset();
#if GAME_ONLINE
            _owner._gameNet.Stop(info.Reason == DisconnectReason.RemoteConnectionClose && info.AdditionalData.AvailableBytes == 0);
#endif
            _owner._race.OnLostServer();
            _owner._liveries.Reset();
            _owner._sentCar = 0;
#if GAME_ONLINE
            _owner._modded.Reset();
            _owner._sheet.Reset();
#endif
            _owner._sentPaint = null;
            _owner._sentFinish = null;
            _owner._sentBuild = null;
            _owner._sentStats = null;
            _owner._sentMap = null;
            _owner._sentCharacter = null;
            _owner._sentOutfit = null;
            _owner._sentPose = null;
            _owner._sentChatColour = 0;
            _owner._sentDoors = 0;
            _owner._sentTrafficFlags = 0;
            _owner._sentPing = -1;
            _owner._sentSignals = 0;
            _owner._sentRace = Protocol.NoRacer;
            _owner._duel.Reset();
#if GAME_ONLINE
            _owner._battle.Clear();
            _owner._ride.Reset();
            _owner._stage.Clear();
#endif
            _owner._spectate.Stop(null);
            _owner._shared.Reset();
            _owner._buildDue = true;
            _owner.ClearRemotes();
        }

        // true = not turned away for good, the next try is already set up
        private bool Retry(RejectReason reason, NetDataReader more)
        {
            if (reason == RejectReason.VersionMismatch && !_owner._legacy)
            {
                _owner._legacy = true;
                _owner._nextConnect = 0f;
                Log.LogInfo("The server is from before rooms, joining it the old way");
                return true;
            }
            if (reason != RejectReason.Queued || more.AvailableBytes < QueueReplyBytes)
                return false;
            var place = QueuePlace.Read(more);
            _owner._queue = place.Ticket;
            _owner._nextConnect = Time.unscaledTime + Mathf.Clamp(place.RetryAfter, 1, 30);
            _owner._status = $"the server is full, you're {place.Position} of {place.Waiting} in line";
            return true;
        }

        private string Rules(NetDataReader more)
        {
            if (more.AvailableBytes < 2)
                return null;
            _owner._rulesAsked = more.GetUShort();
            var text = more.AvailableBytes > 0 ? SafeText.Clean(more.GetString(), 400, true) : "";
            _owner._chat?.AddNotice($"This server's rules: {text}");
            return $"Type {AgreeCommand} to agree and join";
        }

        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channel, DeliveryMethod method)
        {
            if (reader.AvailableBytes < 1)
                return;
            var type = (MsgType)reader.GetByte();
            try
            {
                Receive(type, reader);
            }
            catch (Exception e)
            {
                // a message that doesn't read right gets skipped, it never stops the ones after it
                if (_complained.Add(type))
                    Log.LogWarning($"Skipped a broken {type} message: {e.GetType().Name} {e.Message}");
            }
        }

        private void Receive(MsgType type, NetPacketReader reader)
        {
            switch (type)
            {
                case MsgType.Welcome:
                    // a server with rooms welcomes me again on every room change
                    var moved = _owner._welcomed;
                    if (moved)
                    {
                        _owner.ClearRemotes();
                        _owner._shared.Reset();
                        _owner._sentTrafficFlags = 0;
                        _owner._race.OnLostServer();
                        _owner._duel.Reset();
#if GAME_ONLINE
                        _owner._battle.Clear();
                        _owner._ride.Reset();
                        _owner._stage.Clear();
#endif
                        _owner._spectate.Stop(null);
                    }
                    _owner._rooms.Welcomed(!_owner._legacy);
                    _owner._myId = reader.GetByte();
                    _owner._myName = Clean(reader.GetString(), _owner._myId);
                    for (var n = reader.GetByte(); n > 0; n--)
                        Add(reader.GetByte(), reader.GetString()).TrueModel = reader.GetInt();
                    _owner._nonce = null;
                    if (reader.AvailableBytes >= Identity.NonceBytes)
                    {
                        _owner._nonce = new byte[Identity.NonceBytes];
                        reader.GetBytes(_owner._nonce, Identity.NonceBytes);
                    }
                    _owner._welcomed = true;
                    _owner._welcomedAt = Time.unscaledTime;
                    _owner._sentTrafficFlags = 0;
                    _owner._shared.SetMe(_owner._myId);
#if GAME_ONLINE
                    RaceRank.Welcomed();
#endif
                    _owner._status = $"online as {_owner._myName}";
                    _owner._myAvatar ??= Avatars.Initial(_owner._myName);
                    if (moved)
                        break;
                    _owner._queue = 0;
                    _owner.SendPicture();
                    _owner.Identify();
                    _owner.SendRival(_owner._sentRace);
                    Avatars.FindFont();
                    _owner._tries = 0;
                    if (UpdateCheck.Newer != null)
                        _owner._chat.AddNotice(UpdateCheck.Notice);
                    Log.LogInfo($"Online as {_owner._myName}, player {_owner._myId}, {_owner._remotes.Count} others here");
                    break;
                case MsgType.PlayerJoined:
                    var arrived = Add(reader.GetByte(), reader.GetString());
                    // the game's own room feed says it while its netcode runs
                    if (!_owner.GameRuns)
                        _owner._chat.AddNotice($"{arrived.Name} joined the server");
                    break;
                case MsgType.PlayerLeft:
                    var id = reader.GetByte();
#if GAME_ONLINE
                    _owner._stage.Forget(id);
                    _owner._modded.Forget(id);
                    RaceRank.Forget(id);
#endif
                    if (_owner._remotes.Remove(id, out var gone))
                    {
                        _owner.RemoveRemote(gone);
                        if (!_owner.GameRuns)
                            _owner._chat.AddNotice($"{gone.Name} left the server");
                        Log.LogDebug($"{gone.Name} left");
                    }
                    break;
                case MsgType.CarChanged:
                    if (_owner._remotes.TryGetValue(reader.GetByte(), out var changed))
                        changed.TrueModel = reader.GetInt();
#if GAME_ONLINE
                    _owner._modded.LookSoon();
#endif
                    break;
                case MsgType.CarPainted:
                    if (_owner._remotes.TryGetValue(reader.GetByte(), out var painted))
                    {
                        var paint = reader.GetRemainingBytes();
                        if (!CarPaint.Valid(paint))
                            Log.LogWarning($"Bad paint from {painted.Name}, {paint.Length} bytes");
                        else if (painted.Paint == null || !paint.SequenceEqual(painted.Paint))
                            painted.Paint = paint;
                    }
                    break;
                case MsgType.PlayerBlob:
                    if (_owner._remotes.TryGetValue(reader.GetByte(), out var owner))
                    {
                        var kind = (BlobKind)reader.GetByte();
                        if (kind == BlobKind.Hit)
                            _owner._hits.Receive(owner, _owner._myId, reader.GetRemainingBytes());
                        else if (kind == BlobKind.Ping)
                            _owner._pings[owner.Id] = owner.Ping = reader.AvailableBytes >= sizeof(ushort) ? reader.GetUShort() : 0;
                        else
                            ReadBlob(owner, kind, reader.GetRemainingBytes());
                    }
                    break;
                case MsgType.PlayerAvatar:
                    if (_owner._remotes.TryGetValue(reader.GetByte(), out var pictured))
                    {
                        var picture = Avatars.Decode(reader.GetRemainingBytes());
                        if (picture != null)
                        {
                            pictured.Avatar = picture;
                            pictured.HasPicture = true;
                        }
                    }
                    break;
#if GAME_ONLINE
                case MsgType.RaceStage:
                    _owner._stage.Receive(reader);
                    break;
#endif
                case MsgType.ChatLook:
                    var look = ChatLook.Read(reader);
                    var face = Avatars.Decode(look.Avatar);
                    foreach (var said in look.Lines)
                        _owner._looks[said] = (look, face);
                    break;
                case MsgType.ChatMessage:
                    var spoke = reader.GetByte();
                    if (_owner._remotes.TryGetValue(spoke, out var speaker))
                        _owner._chat.Add(speaker.Tag, speaker.Crew, spoke, speaker.Avatar, speaker.HasPicture, SafeText.Clean(reader.GetString(Protocol.MaxChatLength), Protocol.MaxChatLength, true));
                    break;
                case MsgType.CrewChatMessage:
                    if (_owner._remotes.TryGetValue(reader.GetByte(), out var mate))
                        _owner._chat.AddCrew(mate.Name, mate.Avatar, mate.HasPicture, SafeText.Clean(reader.GetString(Protocol.MaxChatLength), Protocol.MaxChatLength, true));
                    break;
                case MsgType.CrewList:
                    _owner._crews.Read(reader, _owner._steamId);
                    // the crew tag over a car is what the server says, not what the car's game says
                    foreach (var remote in _owner._remotes.Values)
                    {
                        remote.ServerCrew = _owner._crews.CrewOf(remote.Id);
                        remote.CrewColour = _owner._crews.ColourOf(remote.ServerCrew);
                    }
                    break;
                case MsgType.CrewColours:
                    _owner._crews.ReadColours(reader);
                    foreach (var remote in _owner._remotes.Values)
                        remote.CrewColour = _owner._crews.ColourOf(remote.ServerCrew);
                    break;
                case MsgType.CrewStats:
                    _owner._crews.ReadStats(reader);
                    break;
                case MsgType.CrewNotice:
                    _owner._chat.AddNotice(reader.GetString());
                    break;
                case MsgType.RaceOffer:
                    _owner._race.OnOffer(reader, _owner._myId);
                    break;
                case MsgType.RaceStart:
                    _owner._race.OnStart(reader);
                    break;
                case MsgType.RaceCancelled:
                    _owner._race.OnCancelled(reader.GetString());
                    break;
                case MsgType.RaceGo:
                    // the server's moment in its own clock, litenetlib's ping keeps the gap between the clocks
                    _owner._race.OnGo(reader.AvailableBytes >= sizeof(long) && _owner._peer != null
                        ? reader.GetLong() - _owner._peer.RemoteTimeDelta : 0);
                    break;
                case MsgType.RaceResult:
                    _owner._race.OnResult(reader.GetByte(), reader.GetInt(), reader.GetInt());
                    break;
                case MsgType.RaceRestage:
                    _owner._race.OnRestage(reader.GetByte());
                    break;
                case MsgType.RaceEnded:
                    _owner._race.OnEnded(reader.GetByte(), (RaceEnd)reader.GetByte());
                    break;
                case MsgType.PlayerWalk:
                    if (_owner._remotes.TryGetValue(reader.GetByte(), out var walker))
                    {
                        var walk = WalkState.Read(reader);
                        if (walk.IsSane)
                        {
                            walker.Walk = walk;
                            walker.WalkSeen = Time.unscaledTime;
                        }
                    }
                    break;
                case MsgType.CarStateBatch:
                case MsgType.CarMotionBatch:
                    var now = (long)_owner._frameMs;
                    var motion = type == MsgType.CarMotionBatch;
                    while (reader.AvailableBytes >= 1 + CarState.Size + CarState.DriveSize + (motion ? CarState.MotionSize : 0))
                    {
                        var from = reader.GetByte();
                        var state = CarState.Read(reader);
                        state.ReadDrive(reader);
                        if (motion)
                            state.ReadMotion(reader);
                        if (state.IsSane && _owner._remotes.TryGetValue(from, out var remote))
                        {
                            remote.Interp.Push(state, now);
#if GAME_ONLINE
                            remote.Game.Push(state, now / 1000.0);
#endif
                            var flipped = remote.Drive.Solid != state.Solid;
                            remote.Drive = state;
                            if (flipped && remote.Car != null)
                                RemoteCars.SetCollisions(remote.Car);
                        }
                    }
                    break;
                case MsgType.LiveryPart:
                    _owner._liveries.OnPart(reader);
                    break;
                case MsgType.TrafficRole:
#if GAME_ONLINE
                    if (GameCars)
                        break;
#endif
                    _owner._shared.OnRole(reader.GetByte(), reader.GetBool());
                    break;
                case MsgType.TrafficSpawn:
                    _owner._shared.OnSpawns(reader);
                    break;
                case MsgType.TrafficBatch:
                    _owner._shared.OnBatch(reader, (long)_owner._frameMs);
                    break;
                case MsgType.TrafficGone:
                    _owner._shared.OnGone(reader);
                    break;
#if GAME_ONLINE
                case MsgType.GamePacket:
                    var sender = reader.GetByte();
                    var lane = reader.GetByte();
                    _owner.GetGame(sender, lane, reader.RawData, reader.Position, reader.AvailableBytes);
                    break;
                case MsgType.CarMods:
                    _owner._modded.Declared(reader);
                    break;
                case MsgType.CarDetails:
                    if (CarDetails.TryReadAsk(reader, out var number, out var names))
                        _owner._sheet.Asked(number, names);
                    break;
                case MsgType.RaceRank:
                    RaceRank.Receive(reader);
                    break;
#endif
                case MsgType.LiveRaces:
                case MsgType.BetSlip:
                    _owner._bets.Receive(type, reader, Time.unscaledTime);
                    break;
#if GAME_ONLINE
                case MsgType.BattleState:
                case MsgType.CrewRatings:
                    _owner._battle.Receive(type, reader);
                    break;
#endif
                default:
                    _owner._rooms.Receive(type, reader, Time.unscaledTime);
                    break;
            }
        }

        // anything else is from a newer client
        private static void ReadBlob(Remote remote, BlobKind kind, byte[] blob)
        {
            if (kind == BlobKind.Build)
                ReadBuild(remote, blob.Length > 0 ? blob : null);
            else if (kind == BlobKind.Stats)
                remote.Stats = PlayerStats.Parse(blob);
            else if (kind == BlobKind.Map)
                remote.ReadMap(blob);
            else if (kind == BlobKind.Hinges)
                remote.Hinges = blob.Length > 0 ? (byte)(blob[0] & CarDoors.All) : (byte)0;
            else if (kind == BlobKind.Signals)
                remote.Signals = blob.Length > 0 ? blob[0] : (byte)0;
            else if (kind == BlobKind.Duel)
                remote.Duel = DuelState.Read(blob);
            else if (kind == BlobKind.Race)
            {
                remote.RaceRival = blob.Length > 0 ? blob[0] : Protocol.NoRacer;
                remote.KnowsTies = blob.Length > 1 && blob[1] > 0;
            }
            else if (kind == BlobKind.ChatColour)
                remote.ChatColour = blob.Length == 1 && blob[0] < ChatBox.Picks.Length ? blob[0] : (byte)0;
            else if (kind == BlobKind.Character)
                Characters.Read(remote, blob);
#if GAME_ONLINE
            else if (kind == BlobKind.Outfit)
                Wardrobe.Read(remote.Id, blob);
            else if (kind == BlobKind.Ride)
                remote.Ride = RideState.Read(blob);
            else if (kind == BlobKind.Pose)
                Poses.Read(remote.Id, blob);
#endif
#if URP
            else if (kind == BlobKind.Finish && CarPaint.ValidFinish(blob) && (remote.Finish == null || !blob.SequenceEqual(remote.Finish)))
                remote.Finish = blob;
#endif
        }

        // the same car sent again changes nothing, it only gets rebuilt when the owner actually changed it
        private static void ReadBuild(Remote remote, byte[] build)
        {
            if (build != null && remote.Build != null && build.SequenceEqual(remote.Build))
                return;
            remote.TrueBuild = build;
            remote.Rebuilds = 0;
        }

        private Remote Add(byte id, string name)
        {
            if (_owner._remotes.Remove(id, out var bot))
            {
                _owner.RemoveRemote(bot);
            }
            name = Clean(name, id);
            var remote = new Remote { Id = id, Name = name, Avatar = Avatars.Initial(name), ServerCrew = _owner._crews.CrewOf(id) };
#if GAME_ONLINE
            Wardrobe.Forget(id);
            Poses.Forget(id);
            Driver.Forget(id);
            _owner._modded.Forget(id);
#endif
            remote.CrewColour = _owner._crews.ColourOf(remote.ServerCrew);
            _owner._remotes[id] = remote;
            Log.LogDebug($"{name} joined");
            return remote;
        }

        // the server cleans names too, this is for one that doesn't
        private static string Clean(string name, byte id)
        {
            var clean = SafeText.Clean(name, Protocol.MaxNameLength);
            return clean.Length > 0 ? clean : $"Player {id}";
        }

        private void Complain(DisconnectReason reason)
        {
            if (reason == DisconnectReason.DisconnectPeerCalled)
                return;
            if (_owner._welcomed)
            {
                _owner._tries = 0;
                Log.LogWarning(reason switch
                {
                    DisconnectReason.Timeout => "Lost the server, connection timed out",
                    DisconnectReason.RemoteConnectionClose => "Server closed the connection",
                    _ => $"Disconnected: {reason}",
                });
                return;
            }
            if (_owner._tries != 1)
                return;
            Log.LogWarning($"Couldn't connect to {Host}:{Port}: {reason}, retrying every {ReconnectSeconds:0} s");
            if (reason == DisconnectReason.RemoteConnectionClose)
                return;
            Log.LogWarning("Check your connection and whether the server is still up, or pick another at the garage tv");
        }

        public void OnConnectionRequest(ConnectionRequest request) => request.Reject();

        public void OnNetworkError(System.Net.IPEndPoint endPoint, System.Net.Sockets.SocketError socketError) =>
            Log.LogWarning($"Network error: {socketError}");

        public void OnNetworkReceiveUnconnected(System.Net.IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
            if (!ServerStatus.TryReadReply(reader.RawData, reader.UserDataOffset, reader.UserDataSize, out var online, out var max))
                return;
            _owner._browser.Heard(remoteEndPoint, online, max);
            if (remoteEndPoint.Port == Port)
                _owner._tv.Heard(online, max);
        }

        public void OnNetworkLatencyUpdate(NetPeer peer, int latency) { }

        public void OnConnectionRequestRejected() { }
    }
}
