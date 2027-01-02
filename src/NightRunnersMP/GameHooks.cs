#if GAME_ONLINE
using System;
using BepInEx.Logging;
using HarmonyLib;
using NightRunnersMP.Shared;
using PlanetJem.Multiplayer;
using PlanetJem.Races;

namespace NightRunnersMP;

// the game's hud asks its own online system who is around. while the mod runs the game's netcode those questions get the mod's session as the answer
internal static class GameHooks
{
    private static ManualLogSource _log;
    private static bool _complained;

    public static GameNet Net;
    public static Action<string> Notice;
    public static Func<byte, bool> KnowsTies;

    // players the mod draws itself (older game versions, bots): name, car and where the plate hangs
    public static Func<System.Collections.Generic.List<(byte Slot, string Name, RCC_CarControllerV3 Car, UnityEngine.Transform Anchor)>> Others;

    private static readonly System.Collections.Generic.Dictionary<string, IntPtr> _names = new();
    private static NetNamePlate _blank;
    public static BepInEx.Configuration.ConfigEntry<bool> NrmpTags;
    public static readonly System.Collections.Generic.List<(byte Slot, byte Staff, NamePlateGhost Ghost, bool Meetspot, bool TimeTrial, bool OnFoot, UnityEngine.Vector3 At)> Tags = new();
    public static int TagsFrame = -1;
    public static Func<int, UnityEngine.Color> ChatColor;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        var hooks = typeof(GameHooks);
        harmony.Patch(AccessTools.PropertyGetter(typeof(NetSystem), nameof(NetSystem.CurrentVote)), new HarmonyMethod(hooks, nameof(CurrentVote)));
        harmony.Patch(AccessTools.Method(typeof(NetSystem), nameof(NetSystem.CastVote)), new HarmonyMethod(hooks, nameof(CastVote)));
        harmony.Patch(AccessTools.Method(typeof(NetSystem), nameof(NetSystem.ShownVoteTarget)), new HarmonyMethod(hooks, nameof(ShownVoteTarget)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(NetSystem), nameof(NetSystem.IsChatActive)), new HarmonyMethod(hooks, nameof(IsChatActive)));
        harmony.Patch(AccessTools.Method(typeof(NetSystem), nameof(NetSystem.SendChat)), new HarmonyMethod(hooks, nameof(SendChat)));
        harmony.Patch(AccessTools.Method(typeof(NetSystem), "TickChat"), new HarmonyMethod(hooks, nameof(TickChat)));
        harmony.Patch(AccessTools.Method(typeof(NetSystem), "ApplyNetLiveries"), new HarmonyMethod(hooks, nameof(ApplyNetLiveries)));
        ChatBox.GameChat = () => On && Plugin.GameChat.Value;
        ChatBox.Off = () => On && GodConstant.Instance?.gameSettings is { game_chat: 0 };
        ChatBox.GameLine = ChatLine;
        ChatBox.GameHide = id =>
        {
            if (On && id != 0)
                PlanetJem.Core.GameMaster.Net?.RemoveChatLine(id, true);
        };
        var api = typeof(ServerApi);
        _sendRaw = SendRaw;
        _downloadLivery = DownloadLivery;
        _uploadLivery = UploadLivery;
        _isReachable = IsReachable;
        _apiHooks = new[]
        {
            BepInEx.Unity.IL2CPP.Hook.INativeDetour.CreateAndApply(NativeCode(AccessTools.Method(api, "SendRaw")), _sendRaw, out _gameSendRaw),
            BepInEx.Unity.IL2CPP.Hook.INativeDetour.CreateAndApply(NativeCode(AccessTools.Method(api, nameof(ServerApi.DownloadLivery))), _downloadLivery, out _gameDownloadLivery),
            BepInEx.Unity.IL2CPP.Hook.INativeDetour.CreateAndApply(NativeCode(AccessTools.Method(api, nameof(ServerApi.UploadLivery))), _uploadLivery, out _gameUploadLivery),
            BepInEx.Unity.IL2CPP.Hook.INativeDetour.CreateAndApply(NativeCode(AccessTools.Method(api, nameof(ServerApi.IsReachable))), _isReachable, out _gameIsReachable),
        };
        harmony.Patch(AccessTools.PropertyGetter(typeof(NetSystem), nameof(NetSystem.InSession)), postfix: new HarmonyMethod(hooks, nameof(InSession)));
        harmony.Patch(AccessTools.Method(typeof(NetSystem), nameof(NetSystem.GetNamePlates)), new HarmonyMethod(hooks, nameof(GetNamePlates)));
        harmony.Patch(AccessTools.Method(typeof(NetSystem), nameof(NetSystem.GetMapPlayers)), postfix: new HarmonyMethod(hooks, nameof(GetMapPlayers)));
        foreach (var name in new[] { nameof(ReleaseMeetspot), nameof(RejectMeetspotBay), nameof(IsMeetspotFull), nameof(TryGetMeetspotLayout), nameof(TryGetMeetspotSlots), nameof(GetMeetspotPlayerBays), nameof(GetPlace), nameof(NameOfSlot), nameof(ShownSlotName), nameof(ChallengePlayer), nameof(SendRaceInvite), nameof(RaceTargets), nameof(RaceBetLimit),
            nameof(RepScoreOfSlot), nameof(TryGetSlotGlobalRep), nameof(SlotStaff), nameof(ShownSlotFlag), nameof(IsCreator), nameof(IsRoomMember) })
            harmony.Patch(AccessTools.Method(typeof(NetSystem), name), new HarmonyMethod(hooks, name));
        harmony.Patch(AccessTools.Method(typeof(NetSystem), "CanTakeChallenge"), postfix: new HarmonyMethod(hooks, nameof(CanTakeChallenge)));
        harmony.Patch(AccessTools.Method(typeof(NetSystem), "RingChallenge"), postfix: new HarmonyMethod(hooks, nameof(RingChallenge)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(NetSystem), nameof(NetSystem.PlayerRaceScene)), new HarmonyMethod(hooks, nameof(PlayerRaceScene)));
        harmony.Patch(AccessTools.Method(typeof(NetCars), nameof(NetCars.LocalScene)), postfix: new HarmonyMethod(hooks, nameof(LocalScene)));
        harmony.Patch(AccessTools.Method(typeof(NetCars), nameof(NetCars.SendScene)), postfix: new HarmonyMethod(hooks, nameof(SendScene)));
        harmony.Patch(AccessTools.Method(typeof(NetCars), "SendState"), new HarmonyMethod(hooks, nameof(FeedWatchers)), new HarmonyMethod(hooks, nameof(FedWatchers)));
        harmony.Patch(AccessTools.Method(typeof(NetCars), "RankPhysics"), postfix: new HarmonyMethod(hooks, nameof(RankPhysics)));
        harmony.Patch(AccessTools.Method(typeof(NetCars), nameof(NetCars.CollectTrafficPlayers)), new HarmonyMethod(hooks, nameof(TrafficPlayers)), new HarmonyMethod(hooks, nameof(TrafficPlayersDone)));
        harmony.Patch(AccessTools.Method(typeof(NetTraffic), nameof(NetTraffic.TakeOverAhead)), new HarmonyMethod(hooks, nameof(TakeOverAhead)));
        harmony.Patch(AccessTools.Method(typeof(NetTraffic), nameof(NetTraffic.TryAdopt)), new HarmonyMethod(hooks, nameof(TryAdopt)));
        harmony.Patch(AccessTools.Method(typeof(NetTraffic), nameof(NetTraffic.SendStates)), new HarmonyMethod(hooks, nameof(ShowTraffic)), new HarmonyMethod(hooks, nameof(ShownTraffic)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(NetSystem), nameof(NetSystem.Session)), new HarmonyMethod(hooks, nameof(Session)));
        harmony.Patch(AccessTools.Method(typeof(NetSystem), nameof(NetSystem.ReportPlayerRace)), new HarmonyMethod(hooks, nameof(ReportPlayerRace)));
        harmony.Patch(AccessTools.Method(typeof(GodConstant), nameof(GodConstant.raceRewardsPvp)), new HarmonyMethod(hooks, nameof(PvpRewards)));
        harmony.Patch(AccessTools.Method(typeof(RaceHost), "EndPvpEarly"), new HarmonyMethod(hooks, nameof(EndPvpEarly)));
        harmony.Patch(AccessTools.Method(typeof(RaceHost), "SettlePvp"), new HarmonyMethod(hooks, nameof(SettlePvp)));
        harmony.Patch(AccessTools.Method(typeof(RaceHost), "BeginPvp"), new HarmonyMethod(hooks, nameof(BeginPvp)));
        harmony.Patch(AccessTools.Method(typeof(RaceHost), "NotePvpRound"), new HarmonyMethod(hooks, nameof(NotePvpRound)));
        harmony.Patch(AccessTools.Method(typeof(PlanetJem.Multiplayer.PlayerRace), "SendFinish"), null, new HarmonyMethod(hooks, nameof(FinishSent)));
        harmony.Patch(AccessTools.Method(typeof(PlanetJem.UI.CinematicScreen), "ShowRaceResults"), null, new HarmonyMethod(hooks, nameof(ResultsTitle)));
        HookMeetspotEntry();
        _leftRoom = HasLeftRoom;
        _leftRoomHook = BepInEx.Unity.IL2CPP.Hook.INativeDetour.CreateAndApply(NativeCode(AccessTools.Method(typeof(NetSystem), "HasLeftRoom")), _leftRoom, out _gameLeftRoom);
    }

    internal static unsafe IntPtr NativeCode(System.Reflection.MethodBase method) =>
        *(IntPtr*)(IntPtr)Il2CppInterop.Common.Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method).GetValue(null);

    // the game's own result goes nowhere without its server. the NRMP server gets told, it counts once both games say the same
    private static void ReportPlayerRace(PlanetJem.Multiplayer.PlayerRace race, PlanetJem.Net.RaceWinner winner)
    {
        if (!On || race == null || Voided(race))
            return;
        var other = race.Other.Value;
        var won = Drawn(race) ? Protocol.NoSlot : winner == PlanetJem.Net.RaceWinner.Sender ? Net.Session.LocalSlot.Value : winner == PlanetJem.Net.RaceWinner.Receiver ? other : Protocol.NoSlot;
        _log.LogInfo($"Game netcode race: #{race.Id} with {race.OtherName} (slot {other}) over, {(won == Protocol.NoSlot ? "no winner" : won == other ? "they won" : "I won")}, {race.Race}, bet {race.Bet}");
        Race?.Invoke(GameRaceStage.Ended, other, (int)race.Race, race.Bet, won);
    }

    private static bool PvpRewards(GodConstant __instance)
    {
        if (!_calledOff && (!On || !RaceRank.Free))
            return true;
        __instance.race_cancel();
        __instance.race_rewardMoney = 0;
        __instance.race_rewardProfit = 0;
        _log.LogInfo($"Game netcode race: {(Voided(NetSystem.CurrentPlayerRace) ? "the server went down" : _calledOff ? "a draw" : "unranked")}, bets go back");
        return false;
    }

    // the game hands the race to whoever stays, also when the other one was already over the line
    private static void EndPvpEarly(RaceHost __instance, ref RaceHost.PvpEnd end, ref string message)
    {
        if (Voided(__instance.pvp_))
        {
            message = "The server restarted, the race doesn't count";
            return;
        }
        if (!On || end != RaceHost.PvpEnd.Win || __instance.IsBattle || __instance.pvp_ is not { OtherForfeited: false } race || __instance.playerCar_ is { racer_isFinished: true })
            return;
        if (__instance.roundLosses_ + 1 < PlanetJem.Net.RaceInviteRules.WinsNeeded(__instance.roundTotal_) || !race.TryGetOtherFinish(__instance.pvpRound_, out _, out _, out _))
            return;
        _log.LogInfo($"Game netcode race: {race.OtherName} finished before leaving, that's their win");
        end = RaceHost.PvpEnd.Loss;
    }

    // stays a loss, the game's own void end hangs on a black screen
    private static void SettlePvp(RaceHost __instance) => _calledOff = Voided(__instance.pvp_) || Drawn(__instance.pvp_);

    private const int TieMs = 10;

    // the game gives ties to the challenger and shows a different time than it compares
    private static void NotePvpRound(RaceHost __instance, bool won)
    {
        _tied = false;
        if (!On || __instance.IsBattle || __instance.pvp_ is not { } race || __instance.playerCar_ is not { } mine || __instance.opponentCar_ is not { } theirs)
            return;
        if (!__instance.pvpFinishSent_ || !race.TryGetOtherFinish(__instance.pvpRound_, out var sent, out _, out _))
            return;
        var other = PlanetJem.Multiplayer.PlayerRace.AsSent(sent);
        var gap = (int)Math.Round((__instance.pvpLocalFinishAt_ - other) * 1000);
        var tie = Math.Abs(gap) <= TieMs && KnowsTies?.Invoke(race.Other.Value) == true;
        var first = Math.Min(__instance.pvpLocalFinishAt_, other);
        mine.timeText = Clock((tie ? first : __instance.pvpLocalFinishAt_) - __instance.pvpLaunchAt_);
        theirs.timeText = Clock((tie ? first : other) - __instance.pvpLaunchAt_);
        _log.LogInfo($"Game netcode race: round {__instance.pvpRound_}, {Math.Abs(gap)} ms between us{(tie ? ", a tie" : gap < 0 ? ", I was first" : ", they were first")}");
        _tied = tie;
        if (!tie)
            return;
        if (__instance.roundTotal_ <= 1)
        {
            _drawn = race;
            Notice?.Invoke("It's a draw, bets go back");
            return;
        }
        // the game adds the round after this
        if (won)
            __instance.roundWins_--;
        else
            __instance.roundLosses_--;
        Notice?.Invoke("That round was a tie, it gets driven again");
    }

    private static IntPtr _finished;
    private static double _finishedAt;

    private static void FinishSent(PlanetJem.Multiplayer.PlayerRace __instance, double at)
    {
        _finished = __instance.Pointer;
        _finishedAt = at;
        HoldFinish();
    }

    // the game calls it a win if the rival still drives 1 ms after our finish
    public static void HoldFinish()
    {
        if (!On || NetSystem.CurrentPlayerRace is not { } race || race.Pointer != _finished || KnowsTies?.Invoke(race.Other.Value) != true)
            return;
        if (race.OtherProgressAt > _finishedAt && race.OtherProgressAt <= _finishedAt + (TieMs + 1) / 1000.0)
            race.OtherProgressAt = _finishedAt;
    }

    private static void BeginPvp()
    {
        _tied = false;
        _drawn = null;
    }

    private const string DrawTitle = "DRAW";
    private static bool _tied;
    private static string _title;

    private static void ResultsTitle(PlanetJem.UI.CinematicScreen __instance)
    {
        foreach (var text in __instance.GetComponentsInChildren<TMPro.TMP_Text>(true))
        {
            if (text.name != "UI_Text_results")
                continue;
            if (On && _tied)
            {
                if (text.text != DrawTitle)
                    _title = text.text;
                text.text = DrawTitle;
            }
            else if (_title != null && text.text == DrawTitle)
                text.text = _title;
        }
    }

    private static string Clock(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"mm\:ss\.ff", System.Globalization.CultureInfo.InvariantCulture);

    private static PlanetJem.Multiplayer.PlayerRace _drawn;

    private static bool Drawn(PlanetJem.Multiplayer.PlayerRace race) => race != null && _drawn != null && race.Pointer == _drawn.Pointer;

    private static bool _calledOff;
    private static PlanetJem.Multiplayer.PlayerRace _voided;

    public static void VoidRace() => _voided = NetSystem.CurrentPlayerRace;

    private static bool Voided(PlanetJem.Multiplayer.PlayerRace race) => race != null && _voided != null && race.Pointer == _voided.Pointer;

    private static void InSession(ref bool __result)
    {
        if (Net is { Running: true })
            __result = true;
    }

    private static bool On => Net is { Running: true };

    public static Action<string> Say;
    public static Action<GameRaceStage, byte, int, int, byte> Race;
    // the race scene of the racer i'm watching, 0 = not watching
    public static byte WatchScene;
    // in the passenger seat my own car is dragged along inside the driver's
    public static bool Aboard;
    // test rig only: stand in a race scene without a race
    public static byte TestRaceScene;
    // no map or race has this number, so a watcher's car shows for nobody while its states still say where it is
    private const byte NowhereScene = 191;
    public static Action<bool> Vote;
    private static NetRoomVote _vote;

    public static bool ShowVote(VoteInfo vote)
    {
        if (!On)
            return false;
        try
        {
            if (_vote == null || _vote.Id != vote.Id)
                _vote = new NetRoomVote { Id = vote.Id };
            _vote.Action = vote.Action == VoteAction.Ban ? NetRoomVote.BAN : NetRoomVote.KICK;
            _vote.TargetSlot = vote.Target;
            _vote.TargetName = vote.TargetName ?? "";
            _vote.TargetAccount = Net.MemberOf(vote.Target)?.Account ?? "";
            _vote.StarterSlot = vote.Starter;
            _vote.Reason = vote.Reason ?? "";
            _vote.Yes = vote.Yes;
            _vote.No = vote.No;
            _vote.Voters = vote.Voters;
            _vote.Needed = vote.Needed;
            _vote.EndsAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + vote.EndsInMs;
            _vote.Result = vote.Result == VoteResult.Passed ? NetRoomVote.PASSED : vote.Result == VoteResult.Failed ? NetRoomVote.FAILED : "";
            _vote.Mine = vote.Mine < 0 ? "" : vote.Mine > 0 ? "yes" : "no";
            _vote.CanVote = vote.CanVote;
            _log.LogInfo($"Vote {vote.Id}: {vote.Action} {vote.TargetName} (slot {vote.Target}) by slot {vote.Starter}, {vote.Yes} yes {vote.No} no of {vote.Voters}, {vote.Needed} needed, {vote.Result}, {vote.EndsInMs / 1000} s left{(vote.CanVote ? "" : ", no vote for me")}");
            var room = Net.Room;
            PlanetJem.Core.GameMaster.Net?.feed_?.OnVote(_vote, Net.Me, room != null && room.Name.Length > 0 ? room.Name : "NRMP", _vote.TargetName);
            return true;
        }
        catch (Exception e)
        {
            _log.LogError($"Game vote failed: {e}");
            return false;
        }
    }

    private static bool CurrentVote(ref NetRoomVote __result)
    {
        if (!On)
        {
            _vote = null;
            return true;
        }
        __result = _vote;
        return false;
    }

    private static bool CastVote(bool yes, Il2CppSystem.Action<string> done, ref bool __result)
    {
        if (!On)
            return true;
        __result = _vote != null && _vote.IsRunning && _vote.CanVote;
        if (__result)
        {
            _log.LogInfo($"Vote {_vote.Id}: I vote {(yes ? "yes" : "no")}");
            Vote?.Invoke(yes);
            done?.Invoke(null);
        }
        return false;
    }

    private static bool ShownVoteTarget(NetRoomVote vote, ref string __result)
    {
        if (!On)
            return true;
        __result = vote?.TargetName ?? "";
        return false;
    }
    private static long _unnumbered;

    private const string ChatRoom = "nrmp";

    // without a room of its own the game clears the livery of every new car once
    private static bool ApplyNetLiveries() => !On;

    // the game's own tick reads the chat from its service and empties the window when it has no room there
    private static bool TickChat(NetSystem __instance)
    {
        if (!On || !Plugin.GameChat.Value)
        {
            if (__instance.chatRoom_ == ChatRoom)
            {
                __instance.chatRoom_ = null;
                __instance.chatLines_.Clear();
            }
            // NRMP's own chat box is up, the game's window stays shut and its tick stays off the game's service
            return !On;
        }
        // the chat switch in the game's own settings
        var off = GodConstant.Instance?.gameSettings is { game_chat: 0 };
        if (off != __instance.chatOff_)
        {
            __instance.chatOff_ = off;
            _log.LogInfo($"Game chat: switched {(off ? "off" : "on")} in the game's settings");
        }
        if (__instance.chatRoom_ != ChatRoom)
        {
            __instance.chatRoom_ = ChatRoom;
            __instance.chatLines_.Clear();
            __instance.EnsureChatWindow();
            var net = __instance;
            __instance.feed_.ChatLine = Il2CppInterop.Runtime.DelegateSupport.ConvertDelegate<Il2CppSystem.Func<string, bool>>(new Func<string, bool>(text => net.TryAddChatSystemLine(text)));
            _log.LogInfo("Game chat: the game's own window is on");
        }
        return false;
    }

    private static bool IsChatActive(NetSystem __instance, ref bool __result)
    {
        if (!On)
            return true;
        __result = Plugin.GameChat.Value && !__instance.chatOff_;
        return false;
    }

    private static bool SendChat(string text, ref bool __result)
    {
        if (!On)
            return true;
        text = NetChatText.Clean(text);
        __result = !string.IsNullOrEmpty(text) && !PlanetJem.Core.GameMaster.Net.chatOff_;
        if (__result)
            Say?.Invoke(text);
        _log.LogInfo($"Game chat: {(__result ? "sent" : "nothing to send")}");
        return false;
    }

    private static void ChatLine(long id, string from, string text, bool own)
    {
        if (!On || !Plugin.GameChat.Value)
            return;
        try
        {
            var net = PlanetJem.Core.GameMaster.Net;
            if (net == null)
                return;
            if (net.chatRoom_ != ChatRoom)
                TickChat(net);
            if (net.chatOff_)
                return;
            // the game drops a line whose number it already has, lines the server didn't number count down from -1
            if (from.Length == 0)
                net.TryAddChatSystemLine(text);
            else
                net.AddChatLine(new NetChatLine(id != 0 ? id : --_unnumbered, "", from, text, false, own));
        }
        catch (Exception e)
        {
            if (!_complained)
                _log.LogError($"Game chat failed: {e}");
            _complained = true;
        }
    }

    // NRMP's own tags are drawn from what the game would have put on its plates, an empty list hides those
    private static unsafe void KeepTags(Il2CppSystem.Collections.Generic.List<NetNamePlate> from)
    {
        Tags.Clear();
        TagsFrame = UnityEngine.Time.frameCount;
        var items = (byte*)(*(IntPtr*)(from.Pointer + 2 * IntPtr.Size)) + 4 * IntPtr.Size;
        for (var index = 0; index < from.Count; index++)
        {
            var plate = items + index * GameNet.PlateSize;
            var car = *(IntPtr*)(plate + 0x20);
            var anchor = *(IntPtr*)(plate + 0x28);
            UnityEngine.Transform at = null;
            if (car != IntPtr.Zero)
            {
                var controller = new RCC_CarControllerV3(car);
                if (controller != null)
                    at = controller.transform;
            }
            else if (anchor != IntPtr.Zero)
                at = new UnityEngine.Transform(anchor);
            if (at != null)
                Tags.Add((*plate, plate[0x18], (NamePlateGhost)plate[0x30], plate[0x31] != 0, plate[0x32] != 0, car == IntPtr.Zero, at.position));
        }
    }

    // so every player gets the game's own plate, whoever draws the car
    private static unsafe void AddOthers(Il2CppSystem.Collections.Generic.List<NetNamePlate> into)
    {
        var others = Others?.Invoke();
        if (others == null || others.Count == 0)
            return;
        _blank ??= new NetNamePlate();
        var first = into.Count;
        for (var index = 0; index < others.Count; index++)
            into.Add(_blank);
        var items = (byte*)(*(IntPtr*)(into.Pointer + 2 * IntPtr.Size)) + 4 * IntPtr.Size;
        for (var index = 0; index < others.Count; index++)
        {
            var other = others[index];
            var plate = items + (first + index) * GameNet.PlateSize;
            new Span<byte>(plate, GameNet.PlateSize).Clear();
            *plate = other.Slot;
            if (!_names.TryGetValue(other.Name, out var name))
            {
                name = Il2CppInterop.Runtime.IL2CPP.ManagedStringToIl2Cpp(other.Name);
                Il2CppInterop.Runtime.IL2CPP.il2cpp_gchandle_new(name, false);
                _names[other.Name] = name;
            }
            *(IntPtr*)(plate + 0x8) = name;
            var flag = Net.FlagOf(other.Slot);
            *(IntPtr*)(plate + 0x10) = flag != null ? flag.Pointer : IntPtr.Zero;
            plate[0x18] = Net.StaffOf(other.Slot);
            *(IntPtr*)(plate + 0x20) = other.Car != null ? other.Car.Pointer : IntPtr.Zero;
            *(IntPtr*)(plate + 0x28) = other.Anchor.Pointer;
        }
    }

    private const int MapPlayerSize = 0x40;

    // the arrows on the minimap and the pause map: moved smoothly, and in the player's chat colour instead of the car's
    private static unsafe void GetMapPlayers(Il2CppSystem.Collections.Generic.List<NetMapPlayer> into)
    {
        if (!On || into == null)
            return;
        var recolour = ChatColor != null && !Plugin.GameChat.Value;
        var items = (byte*)(*(IntPtr*)(into.Pointer + 2 * IntPtr.Size)) + 4 * IntPtr.Size;
        for (var index = 0; index < into.Count; index++)
        {
            var player = items + index * MapPlayerSize;
            if (Net.TryMapPose(*player, out var position, out var forward))
            {
                *(UnityEngine.Vector3*)(player + 0x10) = position;
                *(UnityEngine.Vector3*)(player + 0x1C) = forward;
            }
            if (recolour)
                *(UnityEngine.Color*)(player + 0x28) = ChatColor(*player);
        }
    }

    // every call the game makes to its own service is sent to a closed port on this machine, so it fails without leaving it
    private const string Nowhere = "http://127.0.0.1:9/";

    private static readonly System.Collections.Generic.HashSet<string> _blocked = new();

    private static void Blocked(string method, string url)
    {
        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : "?";
        if (_blocked.Add(method + path))
            _log.LogInfo($"Call to the game's own service stopped: {method} {path}");
    }

    // these all take a token, so they are hooked below Harmony like the meetspot entry
    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private delegate IntPtr ApiSendRaw(IntPtr result, IntPtr method, IntPtr url, IntPtr login, IntPtr json, int timeout, IntPtr token, IntPtr info);

    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private delegate IntPtr ApiDownloadLivery(IntPtr result, IntPtr serverUrl, IntPtr url, IntPtr token, IntPtr info);

    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private delegate IntPtr ApiUploadLivery(IntPtr result, IntPtr serverUrl, IntPtr login, IntPtr body, IntPtr token, IntPtr info);

    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private delegate IntPtr ApiIsReachable(IntPtr result, IntPtr serverUrl, IntPtr token, IntPtr info);

    private static ApiSendRaw _sendRaw, _gameSendRaw;
    private static ApiDownloadLivery _downloadLivery, _gameDownloadLivery;
    private static ApiUploadLivery _uploadLivery, _gameUploadLivery;
    private static ApiIsReachable _isReachable, _gameIsReachable;
    private static BepInEx.Unity.IL2CPP.Hook.INativeDetour[] _apiHooks;
    private static IntPtr _nowhere;

    private static IntPtr NowhereText
    {
        get
        {
            if (_nowhere == IntPtr.Zero)
            {
                _nowhere = Il2CppInterop.Runtime.IL2CPP.ManagedStringToIl2Cpp(Nowhere);
                Il2CppInterop.Runtime.IL2CPP.il2cpp_gchandle_new(_nowhere, true);
            }
            return _nowhere;
        }
    }

    private static IntPtr Stop(string method, IntPtr url)
    {
        try
        {
            Blocked(method, url == IntPtr.Zero ? "" : Il2CppInterop.Runtime.IL2CPP.Il2CppStringToManaged(url));
        }
        catch (Exception e)
        {
            _log.LogError($"Call to the game's own service: {e}");
        }
        return NowhereText;
    }

    private static IntPtr SendRaw(IntPtr result, IntPtr method, IntPtr url, IntPtr login, IntPtr json, int timeout, IntPtr token, IntPtr info) =>
        _gameSendRaw(result, method, Stop(method == IntPtr.Zero ? "?" : Il2CppInterop.Runtime.IL2CPP.Il2CppStringToManaged(method), url), login, json, timeout, token, info);

    private static IntPtr DownloadLivery(IntPtr result, IntPtr serverUrl, IntPtr url, IntPtr token, IntPtr info)
    {
        var nowhere = Stop("livery", url);
        return _gameDownloadLivery(result, nowhere, nowhere, token, info);
    }

    private static IntPtr UploadLivery(IntPtr result, IntPtr serverUrl, IntPtr login, IntPtr body, IntPtr token, IntPtr info) =>
        _gameUploadLivery(result, Stop("call", serverUrl), login, body, token, info);

    private static IntPtr IsReachable(IntPtr result, IntPtr serverUrl, IntPtr token, IntPtr info) =>
        _gameIsReachable(result, Stop("call", serverUrl), token, info);

    private static bool Session(ref PlanetJem.Net.ISession __result)
    {
        if (!On)
            return true;
        __result = Net.Session;
        return false;
    }

    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private delegate IntPtr MeetspotEntry(IntPtr result, int id, IntPtr tokenSource, IntPtr method);

    private static MeetspotEntry _meetspotEntry;
    private static MeetspotEntry _gameMeetspotEntry;
    private static BepInEx.Unity.IL2CPP.Hook.INativeDetour _meetspotEntryHook;

    // a token is one pointer and comes in a register. interop reads a struct argument as an address, so a Harmony hook here gets a broken token and the game dies in Register
    private static void HookMeetspotEntry()
    {
        _meetspotEntry = RequestMeetspotEntry;
        _meetspotEntryHook = BepInEx.Unity.IL2CPP.Hook.INativeDetour.CreateAndApply(NativeCode(AccessTools.Method(typeof(NetSystem), nameof(NetSystem.RequestMeetspotEntryAsync))), _meetspotEntry, out _gameMeetspotEntry);
    }

    private static unsafe IntPtr RequestMeetspotEntry(IntPtr result, int id, IntPtr tokenSource, IntPtr method)
    {
        if (!On)
            return _gameMeetspotEntry(result, id, tokenSource, method);
        try
        {
            var spot = (GodConstant.MeetSpots_All)id;
            _log.LogInfo($"Game netcode: asking for a place in meetspot {spot}");
            var token = tokenSource == IntPtr.Zero ? Il2CppSystem.Threading.CancellationToken.None : new Il2CppSystem.Threading.CancellationTokenSource(tokenSource).Token;
            var task = Net.Rooms.RequestAsync(Net.Session, spot, token);
            // UniTask<MeetspotEntryResult> is 16 bytes: source, result, token
            Buffer.MemoryCopy((void*)Il2CppInterop.Runtime.IL2CPP.il2cpp_object_unbox(task.Pointer), (void*)result, 16, 16);
            return result;
        }
        catch (Exception e)
        {
            _log.LogError($"Game netcode: meetspot entry failed, {e}");
            return _gameMeetspotEntry(result, id, tokenSource, method);
        }
    }

    private static bool ReleaseMeetspot()
    {
        if (!On)
            return true;
        _log.LogInfo("Game netcode: leaving the meetspot");
        Net.Rooms.Release(Net.Session);
        return false;
    }

    private static bool RejectMeetspotBay()
    {
        if (!On)
            return true;
        Net.Rooms.RejectGrantedBay(Net.Session);
        return false;
    }

    private static bool IsMeetspotFull(GodConstant.MeetSpots_All id, ref bool __result)
    {
        if (!On)
            return true;
        __result = Net.Rooms.IsFull(id, Net.Session);
        return false;
    }

    private static bool TryGetMeetspotLayout(GodConstant.MeetSpots_All id, MeetspotLayout into, ref bool __result)
    {
        if (!On)
            return true;
        __result = Net.Rooms.TryGetLayout(id, Net.Me, into);
        return false;
    }

    private static bool TryGetMeetspotSlots(GodConstant.MeetSpots_All id, ref int players, ref int bays, ref bool full, ref bool __result)
    {
        if (!On)
            return true;
        __result = Net.Rooms.TryGetSlots(id, Net.Session, out players, out bays);
        full = __result && Net.Rooms.IsFull(id, players, bays);
        return false;
    }

    private static bool GetMeetspotPlayerBays(Il2CppSystem.Collections.Generic.List<UnityEngine.Pose> into)
    {
        if (!On)
            return true;
        Net.Rooms.CollectPlayerBays(NetMeetspots.LocalMeetspot(), Net.Me, into);
        return false;
    }

    private static bool GetPlace(PlanetJem.Net.PlayerSlot slot, ref PlanetJem.Net.PlayerPlaceMessage __result)
    {
        if (!On)
            return true;
        __result = Net.Places.Get(Net.Session, slot);
        return false;
    }

    // the game looks in its own room, which NRMP never has, and the meetspot host keeps taking everyone's bay away
    private static bool IsRoomMember(PlanetJem.Net.PlayerSlot slot, ref bool __result)
    {
        if (!On)
            return true;
        __result = System.Linq.Enumerable.Contains(Net.Slots, slot.Value);
        return false;
    }

    private static bool NameOfSlot(PlanetJem.Net.PlayerSlot slot, ref string __result)
    {
        if (!On)
            return true;
        __result = Net.NameOf(slot.Value);
        return false;
    }

    private static bool ShownSlotName(string name, ref string __result)
    {
        if (!On)
            return true;
        __result = name;
        return false;
    }

    private static bool ChallengePlayer(PlanetJem.Net.PlayerSlot slot, ref PlanetJem.Multiplayer.PlayerRace __result)
    {
        if (!On)
            return true;
        __result = null;
        var net = PlanetJem.Core.GameMaster.Net;
        var god = GodConstant.Instance;
        var member = Net.Session.GetMember(slot);
        if (net == null || god == null || member == null)
            return false;
        net.ConfigureRaces();
        if (!Net.Races.CanInvite(member.PlayerId, out var wait))
        {
            _log.LogInfo($"Game netcode race: challenge to slot {slot.Value} ({member.Name}) refused, wait {wait:F0} s");
            return false;
        }
        var race = Net.Races.Challenge(Net.Session, slot, god.player_RepCurrentMeetSpot, god.player_raceCrew, NetSystem.LocalSpec());
        if (race == null)
        {
            _log.LogInfo($"Game netcode race: challenge to slot {slot.Value} ({member.Name}) not started");
            return false;
        }
        Net.Races.NoteSent(race.OtherId);
        var hasSpec = NetSystem.TrySpecOf(god, Net.CarOf(slot.Value), out var spec);
        race.OtherSpec = spec;
        if (PlanetJem.Phone.PhoneController.StartPlayerCall(NetSystem.PlayerCallName(race, hasSpec), (PlanetJem.Phone.PhoneCallType)20, true))
        {
            _log.LogInfo($"Game netcode race: challenged slot {slot.Value} ({member.Name})");
            __result = race;
            return false;
        }
        _log.LogInfo($"Game netcode race: challenge to slot {slot.Value} ({member.Name}) dropped, the phone was busy");
        race.SendHangUp(default);
        Net.Races.End(race);
        return false;
    }

    private static bool SendRaceInvite(PlanetJem.Net.PlayerSlot slot, PlanetJem.Races.RaceId race, int rounds, int bet, bool traffic, bool collisions, ref bool __result)
    {
        if (!On)
            return true;
        __result = false;
        var net = PlanetJem.Core.GameMaster.Net;
        if (net == null)
            return false;
        net.ConfigureRaces();
        RaceRank.Challenging(slot.Value);
        var god = GodConstant.Instance;
        var invite = Net.Races.SendInvite(Net.Session, slot, Net.NameOf(slot.Value), race, rounds, bet, traffic, collisions, god != null ? god.player_RepCurrentMeetSpot : 0, god != null ? god.player_raceCrew : default, NetSystem.LocalSpec());
        __result = invite != null;
        _log.LogInfo($"Game netcode race: invite to slot {slot.Value} ({Net.NameOf(slot.Value)}), {race} x{rounds}, bet {bet}, traffic {traffic}, collisions {collisions}: {(__result ? "sent" : "not sent")}");
        return false;
    }

    private static bool RaceTargets(ref Il2CppSystem.Collections.Generic.List<RaceTarget> __result)
    {
        if (!On)
            return true;
        __result = new Il2CppSystem.Collections.Generic.List<RaceTarget>();
        var god = GodConstant.Instance;
        if (god == null)
            return false;
        foreach (var id in Net.Slots)
        {
            if (id == Net.Me)
                continue;
            var slot = new PlanetJem.Net.PlayerSlot(id);
            var member = Net.Session.GetMember(slot);
            if (member == null)
                continue;
            var place = Net.Places.Get(Net.Session, slot);
            var state = place.Place switch
            {
                PlanetJem.Net.PlayerPlace.Map or PlanetJem.Net.PlayerPlace.Meetspot => place.NoChallenges ? RaceTargetState.NoChallenges : RaceTargetState.Available,
                PlanetJem.Net.PlayerPlace.Garage or PlanetJem.Net.PlayerPlace.Storage => RaceTargetState.Garage,
                PlanetJem.Net.PlayerPlace.TimeTrial => RaceTargetState.TimeTrial,
                PlanetJem.Net.PlayerPlace.AiRace or PlanetJem.Net.PlayerPlace.PlayerRace => RaceTargetState.Racing,
                _ => RaceTargetState.Away,
            };
            var hasSpec = NetSystem.TrySpecOf(god, Net.CarOf(id), out var spec);
            Add(__result, new RaceTarget(slot, member.Name, member.PlayerId, state, spec, hasSpec));
        }
        return false;
    }

    private const int RaceTargetSize = 0x28;

    // interop hands a struct with strings in it to a generic list as a boxed object, so the list would store the pointer. the bytes are copied into the list's array by hand
    private static unsafe void Add(Il2CppSystem.Collections.Generic.List<RaceTarget> list, RaceTarget target)
    {
        var index = list.Count;
        list.Add(target);
        var items = *(IntPtr*)(list.Pointer + 2 * IntPtr.Size);
        Buffer.MemoryCopy((void*)(target.Pointer + 2 * IntPtr.Size), (void*)(items + 4 * IntPtr.Size + index * RaceTargetSize), RaceTargetSize, RaceTargetSize);
    }

    internal static unsafe byte SlotAt(Il2CppSystem.Collections.Generic.List<RaceTarget> list, int index) =>
        *(byte*)(*(IntPtr*)(list.Pointer + 2 * IntPtr.Size) + 4 * IntPtr.Size + index * RaceTargetSize);

    public static unsafe string Describe(Il2CppSystem.Collections.Generic.List<RaceTarget> list)
    {
        var text = "";
        var items = *(IntPtr*)(list.Pointer + 2 * IntPtr.Size);
        for (var index = 0; index < list.Count; index++)
        {
            var at = (byte*)(items + 4 * IntPtr.Size + index * RaceTargetSize);
            text += $"{at[0]} {Il2CppInterop.Runtime.IL2CPP.Il2CppStringToManaged(*(IntPtr*)(at + 8))} {(RaceTargetState)(*(int*)(at + 0x18))} | ";
        }
        return text.Length > 0 ? text : "nobody";
    }

    [System.Runtime.InteropServices.UnmanagedFunctionPointer(System.Runtime.InteropServices.CallingConvention.Cdecl)]
    private delegate byte LeftRoom(IntPtr target, IntPtr method);

    private static LeftRoom _leftRoom;
    private static LeftRoom _gameLeftRoom;
    private static BepInEx.Unity.IL2CPP.Hook.INativeDetour _leftRoomHook;

    // the target comes by reference, which a Harmony hook can't take either. a player who leaves ends the race through the race code, the phone only greys out a name with this
    private static byte HasLeftRoom(IntPtr target, IntPtr method) => On ? (byte)0 : _gameLeftRoom(target, method);

    private static void CanTakeChallenge(bool __result)
    {
        if (!On)
            return;
        var why = "";
        var god = GodConstant.Instance;
        if (!__result && god != null)
        {
            if (god.scene_currentType != GodConstant.Scene_currentType.MEETSPOT)
                why += " not in a meetspot,";
            else if (god.currentmeetspot == null || !god.currentmeetspot.finishedStart)
                why += " meetspot still loading,";
            if (god.game_currentMode != GodConstant.Game_currentMode.null_type)
                why += $" game mode {god.game_currentMode},";
            if (NetSystem.HiddenByRace)
                why += " in a race,";
            if (PlanetJem.Phone.PhoneController.IsCallBusy)
                why += " phone busy,";
            if (god.gameIsPaused)
                why += " game paused,";
            if (PlanetJem.UI.CinematicScreen.IsActive)
                why += " cinematic showing,";
            if (PlanetJem.UI.Pause.PauseController.Current != null)
                why += " pause menu open,";
            if (PlanetJem.PhotoMode.PhotomodeController.IsActive)
                why += " photo mode,";
            if (god.UI_Data != null && god.UI_Data.ui_showWarning)
                why += " a warning is on screen,";
        }
        _log.LogInfo($"Game netcode race: a challenge came in, {(__result ? "this player can take it" : $"this player cannot take it right now:{(why.Length > 0 ? why.TrimEnd(',') : " reason not found")}")}");
    }

    private static void RingChallenge(PlanetJem.Multiplayer.PlayerRace race, bool __result)
    {
        if (On)
            _log.LogInfo($"Game netcode race: phone {(__result ? "rings" : "did not ring")} for a challenge from {race?.OtherName}");
    }

    // the lower of both players' limits, like the game: 200000 a prestige level, plus one
    private static bool RaceBetLimit(PlanetJem.Net.PlayerSlot other, ref int __result)
    {
        if (!On)
            return true;
        __result = Math.Min(RepRules.BetLimit(Net.MemberOf(Net.Me)?.Prestige ?? 0), RepRules.BetLimit(Net.MemberOf(other.Value)?.Prestige ?? 0));
        return false;
    }

    private static bool RepScoreOfSlot(int slot, ref int __result)
    {
        if (!On)
            return true;
        var member = slot is >= 0 and <= byte.MaxValue ? Net.MemberOf((byte)slot) : null;
        __result = member is { } found ? found.Rep + found.Prestige * RepRules.PerPrestige : 0;
        return false;
    }

    private static bool TryGetSlotGlobalRep(PlanetJem.Net.PlayerSlot slot, ref int rep, ref int prestige, ref bool __result)
    {
        if (!On)
            return true;
        var member = Net.MemberOf(slot.Value);
        rep = member?.Rep ?? 0;
        prestige = member?.Prestige ?? 0;
        __result = member != null;
        return false;
    }

    private static bool SlotStaff(PlanetJem.Net.PlayerSlot slot, ref NetStaff __result)
    {
        if (!On)
            return true;
        __result = (NetStaff)Net.StaffOf(slot.Value);
        return false;
    }

    private static bool ShownSlotFlag(PlanetJem.Net.PlayerSlot slot, ref UnityEngine.Sprite __result)
    {
        if (!On)
            return true;
        __result = Net.FlagOf(slot.Value);
        return false;
    }

    private static bool IsCreator(PlanetJem.Net.PlayerSlot slot, ref bool __result)
    {
        if (!On)
            return true;
        __result = Net.Room != null && Net.Room.Creator == slot.Value;
        return false;
    }

    // the game shows the cars of the scene it thinks i'm in
    private static void LocalScene(ref byte __result)
    {
        if (On && WatchScene != 0)
            __result = WatchScene;
    }

    private static void SendScene(ref byte __result)
    {
        if (On && (WatchScene != 0 || Aboard))
            __result = NowhereScene;
    }

    private static readonly System.Collections.Generic.List<NetCar> _watchers = new();

    // the game sends its car once a second to anyone in another scene, that's too little for whoever watches me race
    private static void FeedWatchers(NetCars __instance, byte scene)
    {
        _watchers.Clear();
        if (!On || scene == NowhereScene)
            return;
        foreach (var car in __instance.netCars_)
        {
            if (car is not { HasState: true, Scene: NowhereScene })
                continue;
            car.Scene = scene;
            _watchers.Add(car);
        }
    }

    private static void FedWatchers()
    {
        foreach (var car in _watchers)
            car.Scene = NowhereScene;
        _watchers.Clear();
    }

    private static void RankPhysics(NetCars __instance)
    {
        if (!On)
            return;
        var all = __instance.netCars_;
        for (var slot = 0; slot < all.Length; slot++)
        {
            if (Net.View.Across(slot))
                __instance.physicsAllowed_[slot] = false;
            // the game turns a placed car's wheels up to 45 degrees, its driver's own stop at 35
            if (all[slot] is { IsPhysics: false } held && held.Car != null && held.Car.visual_steerAngle > RCC_WheelCollider.VisualCenterSteerLimit)
                held.Car.visual_steerAngle = RCC_WheelCollider.VisualCenterSteerLimit;
        }
        Net.RankCars();
    }

    private static void TrafficPlayers(NetCars __instance)
    {
        if (On)
            Net.View.Part(__instance);
    }

    private static void TrafficPlayersDone()
    {
        if (On)
            Net.View.Join();
    }

    // only while sending: anyone in this list the rest of the time gets traffic handed over
    private static void ShowTraffic(NetTraffic __instance, out int __state)
    {
        __state = -1;
        if (!On || WatchScene != 0 || Aboard || __instance.netCars_ == null || __instance.players_ == null)
            return;
        __state = __instance.players_.Count;
        __instance.netCars_.CollectTrafficPlayers(NowhereScene, __instance.players_);
    }

    private static void ShownTraffic(NetTraffic __instance, int __state)
    {
        if (__state >= 0 && __instance.players_.Count > __state)
            __instance.players_.RemoveRange(__state, __instance.players_.Count - __state);
    }

    // my car sits on the racer's, the game would hand me the traffic in front of them
    private static bool TakeOverAhead() => !On || WatchScene == 0 && !Aboard;

    private static bool TryAdopt(ref bool __result)
    {
        if (!On || WatchScene == 0 && !Aboard)
            return true;
        __result = false;
        return false;
    }

    private static bool PlayerRaceScene(ref byte __result)
    {
        if (!On)
            return true;
        __result = TestRaceScene;
        var god = GodConstant.Instance;
        var race = Net.Races.Current;
        if (god != null && god.race_isPvp && race != null && (int)race.Step == 4)
            __result = unchecked((byte)((race.IsChallenger ? Net.Me : race.Other.Value) - 64));
        return false;
    }

    private static bool GetNamePlates(Il2CppSystem.Collections.Generic.List<NetNamePlate> into)
    {
        if (Net is not { Running: true })
            return true;
        try
        {
            into.Clear();
            Net.CollectNamePlates(into);
            AddOthers(into);
            if (NrmpTags.Value)
            {
                KeepTags(into);
                into.Clear();
            }
        }
        catch (System.Exception e)
        {
            if (!_complained)
                _log.LogError($"Game name plates failed: {e}");
            _complained = true;
        }
        return false;
    }
}
#endif
