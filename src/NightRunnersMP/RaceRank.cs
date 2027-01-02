#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using LiteNetLib.Utils;
using NightRunnersMP.Shared;
using PlanetJem.Multiplayer;
using PlanetJem.Net;
using PlanetJem.Phone;
using PlanetJem.UI;
using NativeRace = PlanetJem.Multiplayer.PlayerRace;

namespace NightRunnersMP;

internal static class RaceRank
{
    public sealed class Host
    {
        public Action<Action<NetDataWriter>> Send;
        public Func<byte> Me;
        public Func<byte, string> NameOf;
    }

    // past the game's own rows, so none is lit
    private const int Row = 3;
    private const int Collisions = 1;
    private const int Done = 2;
    private const int InputSize = 18;
    private const int LeftPressed = 2;
    private const int RightPressed = 3;
    private const int ConfirmPressed = 4;
    private const int OptionSize = 16;
    private const int OptionLabel = 8;
    private const int MaxShown = 60;

    public static Host Hooks;
    private static ManualLogSource _log;
    private static ConfigEntry<bool> _ranked;
    private static readonly Dictionary<byte, CarRank> Cars = new();
    private static readonly Dictionary<byte, bool> Mine = new();
    private static readonly Dictionary<byte, bool> Theirs = new();
    private static bool _shows;
    private static bool _byPhone;
    private static bool _inSettings;
    private static int _rows;
    private static string _color;
    // 0 = nothing to pick
    private static int _options;
    private static Il2CppStringArray _labels;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate void RouteRaces(IntPtr phone, byte* input, byte confirm, byte cancel, IntPtr method);

    private static RouteRaces _route;
    private static RouteRaces _gameRoute;
    private static INativeDetour _routeHook;

    public static unsafe void Install(Harmony harmony, ConfigFile config, ManualLogSource log)
    {
        _log = log;
        _ranked = config.Bind("Races", "Ranked", true, "Challenge others to ranked races. Off means unranked: no rep and no money. Same as Race in the phone's race settings.");
        var phone = typeof(PhoneController);
        void Patch(Type type, string name, string before, string after = null) => harmony.Patch(AccessTools.Method(type, name),
            before == null ? null : new HarmonyMethod(typeof(RaceRank), before), after == null ? null : new HarmonyMethod(typeof(RaceRank), after));
        Patch(phone, nameof(PhoneController.AppendRaceSettings), nameof(SettingsStart), nameof(SettingsEnd));
        Patch(phone, nameof(PhoneController.AppendRaceRow), null, nameof(AfterRow));
        Patch(phone, nameof(PhoneController.RaceBody), null, nameof(Body));
        Patch(phone, nameof(PhoneController.MostRaceBet), null, nameof(MostBet));
        Patch(phone, nameof(PhoneController.SendRaceChallenge), nameof(PhoneStart), nameof(PhoneEnd));
        Patch(phone, nameof(PhoneController.PostImportantText), nameof(Posted));
        Patch(phone, nameof(PhoneController.CloseCallPrompt), nameof(Picked));
        Patch(typeof(PlayerRaceCall), nameof(PlayerRaceCall.RaceOptions), null, nameof(Options));
        Patch(typeof(PlayerRaceCall), nameof(PlayerRaceCall.AmountQuestion), nameof(Amount));
        Patch(typeof(PlayerRaceCall), nameof(PlayerRaceCall.OfferLine), null, nameof(Offer));
        Patch(typeof(NativeRace), nameof(NativeRace.SendOffer), nameof(Offering));
        // Harmony can't hook this, the input comes by reference
        _route = Route;
        _routeHook = INativeDetour.CreateAndApply(GameHooks.NativeCode(AccessTools.Method(phone, nameof(PhoneController.RouteRaces))), _route, out _gameRoute);
    }

    public static void Welcomed()
    {
        Cars.Clear();
        Mine.Clear();
        Theirs.Clear();
        _shows = false;
        Hooks?.Send(w =>
        {
            w.Put((byte)MsgType.RaceRank);
            w.Put((byte)RankKind.Want);
        });
    }

    public static void Forget(byte slot)
    {
        Cars.Remove(slot);
        Mine.Remove(slot);
        Theirs.Remove(slot);
    }

    public static void Receive(NetDataReader reader)
    {
        if (!reader.TryGetByte(out var kind) || !reader.TryGetByte(out var slot))
            return;
        if (kind == (byte)RankKind.Choice && reader.TryGetBool(out var unranked))
        {
            Theirs[slot] = unranked;
            _log.LogDebug($"Ranked: {Hooks?.NameOf(slot)} challenges {(unranked ? "unranked" : "ranked")}");
        }
        else if (kind == (byte)RankKind.Car && CarRank.TryRead(reader, out var rank))
        {
            Cars[slot] = rank;
            if (slot == Hooks?.Me())
            {
                _shows = true;
                _log.LogInfo($"Ranked: my car is {(rank.Ranked ? "ranked" : $"unranked, {rank.Why}")}");
            }
            Redraw();
        }
    }

    public static bool Unranked(byte slot)
    {
        var race = NetSystem.CurrentPlayerRace;
        return race != null && race.Other.Value == slot && Unranked(race);
    }

    private static bool Unranked(NativeRace race)
    {
        var slot = race.Other.Value;
        return Forced(slot) || (race.IsChallenger ? Mine : Theirs).TryGetValue(slot, out var unranked) && unranked;
    }

    public static bool Free { get; private set; }

    public static void Started(byte slot)
    {
        Free = Unranked(slot);
        if (Free)
            _log.LogInfo($"Ranked: the race with {Hooks?.NameOf(slot)} is unranked, no money and no rep");
    }

    public static void Challenging(byte slot) => Choose(slot, _byPhone && Picks(slot));

    private static bool Picks(byte slot) => !_ranked.Value || Forced(slot);

    private static bool Forced(byte slot) => Why(slot) != null;

    private static CarRank Of(byte slot) => Cars.TryGetValue(slot, out var rank) ? rank : CarRank.Fine;

    private static string Why(byte slot)
    {
        if (!_shows || Hooks == null)
            return null;
        var mine = Of(Hooks.Me());
        var theirs = Of(slot);
        return !mine.Ranked ? Short($"your car has {mine.Why}", mine) : !theirs.Ranked ? Short($"{Hooks.NameOf(slot)}'s car has {theirs.Why}", theirs) : null;
    }

    private static string Short(string text, CarRank rank)
    {
        if (rank.Check == RankCheck.ModdedCar)
            text = text.Replace(" has a modded car", " is modded");
        return Clean(text.Length > MaxShown ? text[..(MaxShown - 3)].TrimEnd() + "..." : text);
    }

    private static string Clean(string text) => text.Replace('<', '(').Replace('>', ')');

    private static void Choose(byte slot, bool unranked)
    {
        if (!_shows || Hooks == null)
            return;
        Mine[slot] = unranked;
        Hooks.Send(w =>
        {
            w.Put((byte)MsgType.RaceRank);
            w.Put((byte)RankKind.Choice);
            w.Put(slot);
            w.Put(unranked);
        });
    }

    private static void Redraw() => Guarded(() =>
    {
        var phone = PhoneController.Current;
        if (phone != null)
            phone.raceDirty_ = true;
    });

    private static void Guarded(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            _log.LogError($"Ranked choice failed: {e}");
        }
    }

    private static byte Target(PhoneController phone) => phone.raceTarget_.Slot.Value;

    private static unsafe void Route(IntPtr self, byte* input, byte confirm, byte cancel, IntPtr method)
    {
        PhoneController phone = null;
        var before = -1;
        Guarded(() =>
        {
            var current = PhoneController.Current;
            if (!_shows || current == null || current.Pointer != self || current.raceStep_ != PhoneController.RaceMenuStep.Settings)
                return;
            phone = current;
            before = phone.raceSetting_;
        });
        if (before != Row)
        {
            _gameRoute(self, input, confirm, cancel, method);
            if (phone != null)
                Guarded(() =>
                {
                    var after = phone.raceSetting_;
                    if (phone.raceStep_ == PhoneController.RaceMenuStep.Settings && (before == Collisions && after == Done || before == Done && after == Collisions))
                        Focus(phone, Row);
                });
            return;
        }
        // moves from collisions so the game keeps its repeat and sounds
        var copy = stackalloc byte[InputSize];
        Buffer.MemoryCopy(input, copy, InputSize, InputSize);
        var pressed = confirm != 0 || copy[LeftPressed] != 0 || copy[RightPressed] != 0;
        copy[LeftPressed] = copy[RightPressed] = copy[ConfirmPressed] = 0;
        phone.raceSetting_ = Collisions;
        _gameRoute(self, copy, 0, cancel, method);
        Guarded(() =>
        {
            if (phone.raceStep_ != PhoneController.RaceMenuStep.Settings)
                return;
            var after = phone.raceSetting_;
            if (after != Collisions)
            {
                if (after != Done)
                    Focus(phone, Collisions);
                return;
            }
            phone.raceSetting_ = Row;
            if (!pressed)
                return;
            if (Forced(Target(phone)))
            {
                UISounds.PlayBack(true);
                return;
            }
            _ranked.Value = !_ranked.Value;
            phone.raceDirty_ = true;
            UISounds.PlayPhoneInput(true);
        });
    }

    private static void Focus(PhoneController phone, int row)
    {
        phone.raceSetting_ = row;
        phone.raceDirty_ = true;
        phone.promptsDirty_ = true;
    }

    private static void SettingsStart(string normal)
    {
        _inSettings = _shows;
        _rows = 0;
        _color = normal;
    }

    private static void SettingsEnd() => _inSettings = false;

    private static void AfterRow(PhoneController __instance)
    {
        if (!_inSettings || ++_rows != Collisions + 1)
            return;
        Guarded(() =>
        {
            var slot = Target(__instance);
            var why = Why(slot);
            var focused = __instance.raceSetting_ == Row;
            __instance.raceText_.AppendLine();
            __instance.AppendRaceRow($"Race: {(Picks(slot) ? "Unranked" : "Ranked")}", focused, focused ? Focused() ?? _color : _color);
            if (why != null)
                __instance.raceText_.Append($"\n{Small(why)}");
        });
    }

    private static string Focused()
    {
        var ui = PlanetJem.Core.GameMaster.UI;
        return ui == null ? null : UnityEngine.ColorUtility.ToHtmlStringRGBA(ui.focusColor_);
    }

    private static string Small(string text) => _color == null ? $"<size=70%>{text}</size>" : $"<size=70%><color=#{_color}>{text}</color></size>";

    private static void Body(PhoneController __instance, ref string __result)
    {
        if (!_shows || string.IsNullOrEmpty(__result))
            return;
        var line = "";
        Guarded(() =>
        {
            switch (__instance.raceStep_)
            {
                case PhoneController.RaceMenuStep.Players when Why(Listed(__instance)) is { } why:
                    line = $"Unranked, {why}";
                    break;
                case PhoneController.RaceMenuStep.Bet or PhoneController.RaceMenuStep.Waiting when Picks(Target(__instance)):
                    line = "Unranked, no rep and no money";
                    break;
            }
        });
        if (line.Length > 0)
            __result += $"\n{Small(line)}";
    }

    // structs with strings in them, read the slot in place
    private static unsafe byte Listed(PhoneController phone)
    {
        var list = phone.raceTargets_;
        var index = phone.racePlayer_;
        if (list == null || index < 0 || index >= list.Count)
            return Protocol.NoSlot;
        return GameHooks.SlotAt(list, index);
    }

    private static void MostBet(PhoneController __instance, ref int __result)
    {
        if (!_shows || __result <= 0)
            return;
        var free = false;
        Guarded(() => free = Picks(Target(__instance)));
        if (free)
            __result = 0;
    }

    private static void PhoneStart(PhoneController __instance)
    {
        _byPhone = true;
        Guarded(() =>
        {
            if (_shows && Picks(Target(__instance)))
                __instance.raceBet_ = 0;
        });
    }

    private static void PhoneEnd() => _byPhone = false;

    private static void Posted(string key, ref string body)
    {
        if (!_shows)
            return;
        var text = body;
        Guarded(() =>
        {
            if (NetSystem.FindRaceInvite(key) is not { } invite)
                return;
            var slot = invite.From.Value;
            var why = Why(slot);
            text += why != null ? $"\nUnranked, {why}" : Theirs.TryGetValue(slot, out var unranked) && unranked ? "\nUnranked, no rep and no money" : "\nRanked";
        });
        body = text;
    }

    // every route is in here twice, the kind picked last comes first
    private static unsafe void Options(Il2CppSystem.Collections.Generic.List<PlayerRaceCall.RaceOption> __result)
    {
        _options = 0;
        if (!_shows || __result == null)
            return;
        Guarded(() =>
        {
            var race = NetSystem.CurrentPlayerRace;
            var count = __result.Count;
            if (race is not { IsChallenger: true } || count == 0)
                return;
            var slot = race.Other.Value;
            var forced = Forced(slot);
            var first = Picks(slot);
            Choose(slot, first);
            var size = 0u;
            if (IL2CPP.il2cpp_class_value_size(Il2CppClassPointerStore<PlayerRaceCall.RaceOption>.NativeClassPtr, ref size) != OptionSize)
            {
                _log.LogWarning($"Ranked: a route on a call is not {OptionSize} bytes, no choice there");
                return;
            }
            var total = forced ? count : count * 2;
            var labels = new Il2CppStringArray(total);
            var filler = new PlayerRaceCall.RaceOption(default, 1);
            for (var index = count; index < total; index++)
            {
                __result.Add(filler);
                Buffer.MemoryCopy(At(__result, index - count), At(__result, index), OptionSize, OptionSize);
            }
            for (var index = 0; index < total; index++)
            {
                if (index < count != first)
                    continue;
                var label = (IntPtr*)(At(__result, index) + OptionLabel);
                labels[index] = $"{IL2CPP.Il2CppStringToManaged(*label)} (unranked)";
                *label = *(IntPtr*)(labels.Pointer + 4 * IntPtr.Size + index * IntPtr.Size);
            }
            _labels = labels;
            _options = forced ? 0 : count;
        });
    }

    private static unsafe byte* At(Il2CppSystem.Collections.Generic.List<PlayerRaceCall.RaceOption> list, int index) =>
        (byte*)(*(IntPtr*)(list.Pointer + 2 * IntPtr.Size) + 4 * IntPtr.Size + index * OptionSize);

    private static void Picked(PhoneController.CallPrompt prompt)
    {
        if (_options == 0 || prompt == null)
            return;
        Guarded(() =>
        {
            if (prompt.Kind != PhoneController.CallPromptKind.Pick || prompt.Pick == null || NetSystem.CurrentPlayerRace is not { } race)
                return;
            var unranked = prompt.Pick.Index >= _options ? _ranked.Value : !_ranked.Value;
            _options = 0;
            _ranked.Value = !unranked;
            Choose(race.Other.Value, unranked);
        });
    }

    private static void Amount(NativeRace race, ref int value, ref int min, ref int max)
    {
        var free = false;
        Guarded(() => free = _shows && race != null && Unranked(race));
        if (free)
            value = min = max = 0;
    }

    private static void Offering(NativeRace __instance, ref int bet)
    {
        var free = false;
        Guarded(() => free = _shows && Unranked(__instance));
        if (free)
            bet = 0;
    }

    private static void Offer(NativeRace race, ref string __result)
    {
        var text = __result;
        Guarded(() =>
        {
            if (!_shows || race == null || !Unranked(race))
                return;
            var why = Why(race.Other.Value);
            text += why != null ? $" Unranked, {why}." : " Unranked.";
        });
        __result = text;
    }
}
#endif
