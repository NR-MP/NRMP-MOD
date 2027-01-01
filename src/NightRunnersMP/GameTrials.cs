#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Il2CppInterop.Runtime;
using NightRunnersMP.Shared;
using PlanetJem.Multiplayer;
using UnityEngine;

namespace NightRunnersMP;

// the game keeps one record per time trial for the room and asks NetSystem for it. on NRMP the record is the best time on the server
internal static unsafe class GameTrials
{
    private const float FirstGapSeconds = 1.5f;
    private const float RefreshGapSeconds = 20f;
    private const float CrewLookSeconds = 10f;
    private const int FirstRoute = (int)meetspot_challenge.MeetspotChallenge_saveID.KIBA_TIME_TRIAL;
    private const int LastRoute = (int)meetspot_challenge.MeetspotChallenge_saveID.MH_yaseoneDownhill_TIME_TRIAL;
    // NetRoomTrial
    private const int TrialAt = 0x0, CrewAt = 0x8, RacerAt = 0xC, RacerKeyAt = 0x10, AccountAt = 0x18, NicknameAt = 0x20, MsAt = 0x28, SpecAt = 0x30, TrialSize = 0x38;

    private sealed class Held
    {
        public string Account, Name, Racer;
        public int Ms;
        public IntPtr Trial, RacerKey, AccountText, NameText, Spec;
        public readonly List<nint> Handles = new();
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte TryGet(int trial, IntPtr found, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte IsOwn(IntPtr trial, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr BestName(IntPtr trial, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void Submit(int trial, long ticks, int spec, IntPtr method);

    private static TryGet _tryGet, _gameTryGet;
    private static IsOwn _isOwn, _gameIsOwn;
    private static BestName _bestName, _gameBestName;
    private static Submit _submit, _gameSubmit;
    private static INativeDetour[] _hooks;
    private static ManualLogSource _log;
    private static readonly Dictionary<int, Held> Records = new();
    private static readonly Dictionary<int, (GodConstant.Race_Crews Crew, string Racer)> Npcs = new();
    private static Online _wired;
    private static string _room;
    private static int _next;
    private static float _askAt, _crewsAt = float.MinValue;
    private static bool _allAsked;

    private static Online Rooms => OnlineScreen.Hooks?.Rooms;

    public static bool Live => Plugin.Leaderboards.Value && GamePage.Live && Rooms is { InAnyRoom: true };

    public static void Install(ManualLogSource log, Func<System.Reflection.MethodBase, IntPtr> code)
    {
        _log = log;
        var net = typeof(NetSystem);
        _tryGet = TryGetRoomTrial;
        _isOwn = IsOwnTrialBest;
        _bestName = TrialBestName;
        _submit = SubmitTrialTime;
        // every one of these takes the record by reference or a time by value, which a Harmony hook can't
        _hooks = new[]
        {
            INativeDetour.CreateAndApply(code(AccessTools.Method(net, nameof(NetSystem.TryGetRoomTrial))), _tryGet, out _gameTryGet),
            INativeDetour.CreateAndApply(code(AccessTools.Method(net, nameof(NetSystem.IsOwnTrialBest))), _isOwn, out _gameIsOwn),
            INativeDetour.CreateAndApply(code(AccessTools.Method(net, nameof(NetSystem.TrialBestName))), _bestName, out _gameBestName),
            INativeDetour.CreateAndApply(code(AccessTools.Method(net, nameof(NetSystem.SubmitTrialTime))), _submit, out _gameSubmit),
        };
    }

    public static void Tick()
    {
        var rooms = Rooms;
        if (rooms != null && _wired != rooms)
        {
            _wired = rooms;
            rooms.TrialsCame += Came;
        }
        if (!Live)
        {
            if (_room != null)
                Forget();
            return;
        }
        var room = rooms.Room.Code ?? "";
        if (_room != room)
        {
            Forget();
            _room = room;
            _askAt = Time.unscaledTime + FirstGapSeconds;
        }
        if (Time.unscaledTime < _askAt)
            return;
        // the server rations these, one at a time
        rooms.SendTrial(_next, 0);
        if (_next == LastRoute)
            _allAsked = true;
        _next = _next == LastRoute ? FirstRoute : _next + 1;
        _askAt = Time.unscaledTime + (_allAsked ? RefreshGapSeconds : FirstGapSeconds);
    }

    private static void Forget()
    {
        _room = null;
        _next = FirstRoute;
        _allAsked = false;
        foreach (var held in Records.Values)
            Free(held);
        Records.Clear();
        _wired?.TrialBoards.Clear();
    }

    private static void Free(Held held)
    {
        foreach (var handle in held.Handles)
            IL2CPP.il2cpp_gchandle_free(handle);
        held.Handles.Clear();
    }

    private static IntPtr Text(Held held, string text)
    {
        var made = IL2CPP.ManagedStringToIl2Cpp(text ?? "");
        held.Handles.Add(IL2CPP.il2cpp_gchandle_new(made, false));
        return made;
    }

    private static void Came(TrialBoard before, TrialBoard now)
    {
        if (!Live || now.Route < FirstRoute || now.Route > LastRoute)
            return;
        var known = Records.TryGetValue(now.Route, out var old);
        if (known)
            Free(old);
        var held = new Held();
        var id = (meetspot_challenge.MeetspotChallenge_saveID)now.Route;
        held.Trial = Text(held, id.ToString());
        if (now.Top.Count > 0)
        {
            held.Account = now.Top[0].Account;
            held.Name = now.Top[0].Name;
            held.Ms = now.Top[0].Ms;
        }
        held.AccountText = held.Account == null ? IntPtr.Zero : Text(held, held.Account);
        held.NameText = Text(held, held.Name);
        held.Spec = Text(held, "");
        var npc = Npc(now.Route);
        held.Racer = npc.Racer;
        held.RacerKey = Text(held, npc.Racer);
        Records[now.Route] = held;
        if (!known || held.Account == null || old.Account == held.Account && old.Ms == held.Ms)
            return;
        _log.LogInfo($"Time trial: {id} has a new record on this server, {held.Name} with {NetSystem.FormatTrialTime(held.Ms)}{(Mine(held) ? " (mine)" : "")}");
        if (Mine(held))
            return;
        var words = new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Il2CppSystem.Object>(4);
        words[0] = PlanetJem.Localization.Locale.GetChallengeSpotName(id, true);
        words[1] = held.Name;
        words[2] = NetSystem.FormatTrialTime(held.Ms);
        words[3] = "";
        PlanetJem.Phone.PhoneController.SendText(PlanetJem.Localization.Locale.net_trial_beaten.Format(words), PlanetJem.Localization.Locale.phone_unknown_number, false, 0);
    }

    private static bool Mine(Held held) => held.Account != null && Rooms?.Me is { } me && me.Id == held.Account;

    // with no time on the server yet the record is the crew racer who holds the spot in this player's game
    private static (GodConstant.Race_Crews Crew, string Racer) Npc(int route)
    {
        // who holds a spot changes as crews fight over it, and it's unknown until the save has loaded
        if (Time.unscaledTime - _crewsAt >= (Npcs.ContainsKey(route) ? CrewLookSeconds : 1f))
        {
            _crewsAt = Time.unscaledTime;
            foreach (var spot in Resources.FindObjectsOfTypeAll<meetspot_challenge>())
            {
                if (spot.meetspotChallenge_type == meetspot_challenge.MeetspotChallenge_type.timeTrial && spot.challenge_currentCrewControl != GodConstant.Race_Crews.neutral)
                    Npcs[(int)spot.meetspotChallenge_saveID] = (spot.challenge_currentCrewControl, spot.challenge_currentRecordRacer ?? "");
            }
        }
        return Npcs.TryGetValue(route, out var npc) ? npc : (GodConstant.Race_Crews.neutral, "");
    }

    private static byte TryGetRoomTrial(int trial, IntPtr found, IntPtr method)
    {
        if (!Live)
            return _gameTryGet(trial, found, method);
        try
        {
            if (!Records.TryGetValue(trial, out var held))
            {
                // not heard from the server yet
                Came(null, new TrialBoard { Route = trial });
                if (!Records.TryGetValue(trial, out held))
                    return _gameTryGet(trial, found, method);
                Records.Remove(trial);
                Stale.Add(held);
            }
            var npc = Npc(trial);
            // no holder known yet: the game's own record stands for now
            if (held.Account == null && npc.Crew == GodConstant.Race_Crews.neutral)
                return _gameTryGet(trial, found, method);
            if (npc.Racer != held.Racer)
            {
                held.Racer = npc.Racer;
                held.RacerKey = Text(held, npc.Racer);
            }
            new Span<byte>((void*)found, TrialSize).Clear();
            *(IntPtr*)(found + TrialAt) = held.Trial;
            *(int*)(found + CrewAt) = (int)npc.Crew;
            *(int*)(found + RacerAt) = -1;
            *(IntPtr*)(found + RacerKeyAt) = held.RacerKey;
            *(IntPtr*)(found + AccountAt) = held.AccountText;
            *(IntPtr*)(found + NicknameAt) = held.NameText;
            *(int*)(found + MsAt) = held.Ms;
            *(IntPtr*)(found + SpecAt) = held.Spec;
            return 1;
        }
        catch (Exception e)
        {
            _log.LogError($"Time trial: the record lookup failed, {e}");
            return _gameTryGet(trial, found, method);
        }
    }

    private static readonly List<Held> Stale = new();

    private static byte IsOwnTrialBest(IntPtr trial, IntPtr method)
    {
        if (!Live)
            return _gameIsOwn(trial, method);
        var account = *(IntPtr*)(trial + AccountAt);
        return (byte)(account != IntPtr.Zero && *(int*)(trial + MsAt) > 0 && Rooms.Me is { } me && me.Id == IL2CPP.Il2CppStringToManaged(account) ? 1 : 0);
    }

    private static IntPtr TrialBestName(IntPtr trial, IntPtr method) => Live ? *(IntPtr*)(trial + NicknameAt) : _gameBestName(trial, method);

    private static void SubmitTrialTime(int trial, long ticks, int spec, IntPtr method)
    {
        if (!Live)
        {
            _gameSubmit(trial, ticks, spec, method);
            return;
        }
        var ms = (int)Math.Round(TimeSpan.FromTicks(ticks).TotalMilliseconds);
        _log.LogInfo($"Time trial: {(meetspot_challenge.MeetspotChallenge_saveID)trial} finished in {NetSystem.FormatTrialTime(ms)} ({(GodConstant.SpecTier)spec} spec), sent to the server");
        Rooms.SendTrial(trial, ms);
    }

    public static string Test(string what)
    {
        var parts = (what ?? "").Split(':');
        switch (parts[0])
        {
            case "state":
                var lines = new List<string> { $"live {Live}, room \"{_room}\", all asked {_allAsked}, next {_next}" };
                var found = stackalloc byte[TrialSize];
                for (var route = FirstRoute; route <= LastRoute; route++)
                {
                    var id = (meetspot_challenge.MeetspotChallenge_saveID)route;
                    var at = (IntPtr)found;
                    if (TryGetRoomTrial(route, at, IntPtr.Zero) == 0)
                        lines.Add($"{id}: no room record");
                    else if (*(IntPtr*)(at + AccountAt) == IntPtr.Zero)
                        lines.Add($"{id}: no time yet, crew {(GodConstant.Race_Crews)(*(int*)(at + CrewAt))} racer \"{Raw.Read(at + RacerKeyAt)}\"");
                    else
                        lines.Add($"{id}: {IL2CPP.Il2CppStringToManaged(TrialBestName(at, IntPtr.Zero))} {NetSystem.FormatTrialTime(*(int*)(at + MsAt))}{(IsOwnTrialBest(at, IntPtr.Zero) != 0 ? " (mine)" : "")}");
                }
                return string.Join("\n", lines);
            case "spots":
                var spots = new List<string>();
                foreach (var spot in Resources.FindObjectsOfTypeAll<meetspot_challenge>())
                {
                    if (spot.meetspotChallenge_type == meetspot_challenge.MeetspotChallenge_type.timeTrial)
                        spots.Add($"{spot.meetspotChallenge_saveID}: active {spot.timeTrial_isActive()}, map text \"{PlanetJem.UI.PauseMap.PauseMapInfo.FormatTimeTrialRecord(spot)}\"");
                }
                return string.Join("\n", spots);
            case "submit":
                SubmitTrialTime(int.Parse(parts[1]), TimeSpan.FromMilliseconds(int.Parse(parts[2])).Ticks, (int)NetSystem.LocalSpec(), IntPtr.Zero);
                return "sent";
            default:
                return "state, spots, submit:<route>:<ms>";
        }
    }
}
#endif
