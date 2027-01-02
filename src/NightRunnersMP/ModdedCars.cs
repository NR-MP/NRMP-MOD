#if GAME_ONLINE
using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using LiteNetLib.Utils;
using NightRunnersMP.Shared;
using PlanetJem.Core;
using PlanetJem.Customization;
using PlanetJem.Multiplayer;
using PlanetJem.Net;
using UnityEngine;
using EngineType = CarEngine.EngineType;
using ModelType = car_carOrigin.ModelType;
using ChassisType = car_carOrigin.ChassisType;

namespace NightRunnersMP;

// a car, front end or engine from another mod shows as a stock S15 to whoever doesn't have that mod
internal sealed class ModdedCars
{
    private sealed class Slot
    {
        public ModPiece[] Pieces = Array.Empty<ModPiece>();
        public byte[] Spawn;
        public byte Lane;
        public SpawnCar Car;
        public bool StandIn;
        public ulong SaidKey;
        public bool SaidHave;
    }

    private const float LookSeconds = 2f;
    private const float MineSeconds = 5f;
    private const int StateSceneAt = 7;
    private const ModelType S15 = ModelType.sannis_livisa_coupe_1999_spec_S;

    public static ConfigEntry<bool> StandIns;

    private readonly Dictionary<byte, Slot> _slots = new();
    private readonly ManualLogSource _log;
    private readonly Action<Action<NetDataWriter>> _send;
    private readonly Action<byte, byte, byte[]> _again;
    private float _nextLook;
    private float _nextMine;
    private ulong _mineSent;
    private bool _said;

    public ModdedCars(ManualLogSource log, Action<Action<NetDataWriter>> send, Action<byte, byte, byte[]> again)
    {
        _log = log;
        _send = send;
        _again = again;
    }

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        try
        {
            harmony.CreateClassProcessor(typeof(NumbersOutsideTheList)).Patch();
        }
        catch (Exception e)
        {
            log.LogWarning($"Cars another mod adds may not show: {e.Message}");
        }
    }

    public static int S15Key => CarKey.All().Find(key => CarKey.Model(key) == S15) is var key && key != 0 ? key : (int)S15;

    public void Reset()
    {
        _slots.Clear();
        _mineSent = 0;
        _said = false;
        _nextMine = 0;
    }

    public void Forget(byte slot) => _slots.Remove(slot);

    public bool ShowsStandIn(byte slot) => _slots.TryGetValue(slot, out var s) && s.StandIn;

    // for the cars the game's own code doesn't draw
    public bool StandsIn(byte slot, int key)
    {
        if (StandIns?.Value == false || key <= 0)
            return false;
        var pieces = _slots.TryGetValue(slot, out var s) ? s.Pieces : Array.Empty<ModPiece>();
        return !HaveAll(pieces) || pieces.Length == 0 && !OriginalCars.HasModel((ushort)key) && !CarKey.All().Exists(k => (ushort)k == (ushort)key);
    }

    public void Declared(NetDataReader reader)
    {
        if (!reader.TryGetByte(out var id) || !ModPiece.TryReadAll(reader, out var pieces))
            return;
        var slot = Of(id);
        slot.Pieces = pieces;
        Look(id, slot);
        LookSoon();
    }

    // a name the game can't read is what makes it use its own stock S15
    public void Incoming(byte from, byte lane, byte[] data, int offset, int length)
    {
        if (length > StateSceneAt && data[offset] == (byte)NetMessageType.CarState)
        {
            if (_slots.TryGetValue(from, out var known) && known.Spawn != null)
                known.Spawn[1] = data[offset + StateSceneAt];
            return;
        }
        if (!SpawnCar.TryRead(data, offset, length, out var car))
            return;
        var slot = Of(from);
        slot.Spawn = data.AsSpan(offset, length).ToArray();
        slot.Lane = lane;
        slot.Car = car;
        var before = slot.StandIn;
        slot.StandIn = IsForeign(slot);
        if (slot.StandIn)
            data.AsSpan(offset + 3, data[offset + 2]).Fill((byte)'?');
        else if (Enum.TryParse<ModelType>(car.Name, out var model))
            AllowAll(model);
        if (slot.StandIn != before)
            Tell(from, slot);
    }

    public void LookSoon() => _nextLook = 0;

    // true = looked again at everyone
    public bool Tick(RCC_CarControllerV3 mine)
    {
        var now = Time.unscaledTime;
        if (mine != null && now >= _nextMine)
        {
            _nextMine = now + MineSeconds;
            LookAtMine(mine);
        }
        if (now < _nextLook)
            return false;
        _nextLook = now + LookSeconds;
        // other mods can still add their cars after we joined
        foreach (var id in new List<byte>(_slots.Keys))
            Look(id, _slots[id]);
        return true;
    }

    // others hear what's on the car before they get the car
    public void Outgoing(RCC_CarControllerV3 mine, byte[] data, int length)
    {
        if (mine != null && SpawnCar.TryRead(data, 0, length, out var car) && Enum.TryParse<ModelType>(car.Name, out var model))
            Say(Pieces(model, car.Chassis, Sunroof(mine), car.Front, car.Engine));
    }

    private Slot Of(byte id) => _slots.TryGetValue(id, out var slot) ? slot : _slots[id] = new Slot();

    private void Look(byte id, Slot slot)
    {
        var key = ModPiece.Key(slot.Pieces);
        var have = key != 0 && HaveAll(slot.Pieces);
        if (key != slot.SaidKey || have != slot.SaidHave)
        {
            slot.SaidKey = key;
            slot.SaidHave = have;
            _send(w =>
            {
                w.Put((byte)MsgType.CarMods);
                w.Put((byte)ModsKind.Seen);
                w.Put(id);
                w.Put(key);
                w.Put(have);
            });
        }
        if (slot.Spawn != null && IsForeign(slot) != slot.StandIn)
            _again(id, slot.Lane, (byte[])slot.Spawn.Clone());
    }

    private void Tell(byte id, Slot slot) =>
        _log.LogInfo($"Slot {id}'s {slot.Car.Name} (chassis {slot.Car.Chassis}, front {slot.Car.Front}, engine {slot.Car.Engine}) {(slot.StandIn ? "is from a mod this game doesn't have, stock S15 instead" : "shows as it is")}");

    private static bool IsForeign(Slot slot)
    {
        if (StandIns?.Value == false)
            return false;
        if (!HaveAll(slot.Pieces))
            return true;
        var car = slot.Car;
        if (car.Original)
            return false;
        if (!Enum.TryParse<ModelType>(car.Name, out var model))
            return true;
        // an older version of the mod says nothing about its car
        return !Fits(slot, ModPart.Car, model, 0) || !Fits(slot, ModPart.Front, model, car.Front) || !Fits(slot, ModPart.Engine, model, car.Engine);
    }

    private static bool Fits(Slot slot, ModPart part, ModelType model, byte value) =>
        OriginalCars.Has(part, (int)model, slot.Car.Chassis, value) || part == ModPart.Front && value == slot.Car.Chassis || part == ModPart.Engine && value == 0
        || Find(part, model, slot.Car.Chassis, value).Count > 0;

    private static bool HaveAll(ModPiece[] pieces) => Array.TrueForAll(pieces, p => p.Id != 0 && Find(p.Part, (ModelType)p.Model, p.Chassis, p.Value).Contains(p.Id));

    // what this game has under those numbers
    private static List<ulong> Find(ModPart part, ModelType model, byte chassis, byte value)
    {
        var found = new List<ulong>();
        foreach (var entry in Entries(model, chassis))
        {
            var id = IdOf(entry, part, value, false);
            if (id != 0)
                found.Add(id);
        }
        return found;
    }

    // the game also checks the first car it finds for the model, that can be another mod's
    private static void AllowAll(ModelType model)
    {
        var entries = GameMaster.CarOrigins?.entries_;
        for (var i = 0; i < (entries?.Count ?? 0); i++)
        {
            if (entries[i]?.Data is { } data && data.Model == model)
                CarRules.Allow(data.Chassis);
        }
    }

    private static List<CarOriginCatalog.Entry> Entries(ModelType model, byte chassis)
    {
        var found = new List<CarOriginCatalog.Entry>();
        var entries = GameMaster.CarOrigins?.entries_;
        for (var i = 0; entries != null && i < entries.Count; i++)
        {
            var data = entries[i].Data;
            if (data != null && data.Model == model && (int)data.Chassis == chassis)
                found.Add(entries[i]);
        }
        return found;
    }

    private static ulong IdOf(CarOriginCatalog.Entry entry, ModPart part, byte value, bool plain)
    {
        switch (part)
        {
            case ModPart.Car:
                return OriginalCars.Hash(entry.Origin?.AssetGUID ?? "");
            case ModPart.Front:
                var fronts = entry.Data.FrontEnds;
                for (var i = 0; fronts != null && i < fronts.Count; i++)
                    if ((int)fronts[i].Chassis == value)
                        return OriginalCars.Hash(fronts[i].Customization?.AssetGUID ?? "");
                return 0;
            default:
                var engine = CarParent.resolveCatalogEngine(entry, (EngineType)value);
                if (engine == null)
                    return 0;
                var parts = engine.CustomizationParts?.AssetGUID ?? "";
                return OriginalCars.Hash(plain ? parts : $"{parts}|{engine.SpecLabel}");
        }
    }

    private static bool Sunroof(RCC_CarControllerV3 car) => car.carLocal?.carOrigin is { hasSunroof: true };

    private void LookAtMine(RCC_CarControllerV3 car)
    {
        var origin = car.carLocal != null ? car.carLocal.carOrigin : null;
        if (origin == null || !NetCarBuilds.TryCapture(car, out var config, out _, out _) || config == null)
            return;
        var body = config.Body;
        var chassis = (byte)config.Chassis;
        var front = body is { HasFrontEndSwap: true } ? (byte)body.FrontEndSwapChassis : chassis;
        Say(Pieces(origin.modelType, chassis, origin.hasSunroof, front, (byte)(config.Powertrain?.EngineType ?? 0)));
    }

    private void Say(ModPiece[] pieces)
    {
        var key = ModPiece.Key(pieces);
        if (key == _mineSent && _said)
            return;
        var plugins = Plugins();
        if (!_said)
            _log.LogInfo($"Mods loaded: {string.Join(", ", plugins.ConvertAll(p => $"{p.Id} ({p.Name})"))}");
        _said = true;
        _mineSent = key;
        foreach (var p in pieces)
            _log.LogInfo($"My car has a modded {p.Part}: {(ModelType)p.Model}, chassis {p.Chassis}, number {p.Value}");
        _send(w =>
        {
            w.Put((byte)MsgType.CarMods);
            w.Put((byte)ModsKind.Mine);
            ModPiece.WriteAll(w, pieces);
            PluginList.WriteAll(w, plugins);
        });
    }

    private static List<(string Id, string Name)> Plugins()
    {
        var found = new List<(string, string)>();
        foreach (var plugin in IL2CPPChainloader.Instance.Plugins.Values)
            found.Add((plugin.Metadata.GUID, plugin.Metadata.Name));
        return found;
    }

    private static ModPiece[] Pieces(ModelType model, byte chassis, bool sunroof, byte front, byte engine)
    {
        var entries = Entries(model, chassis);
        var entry = entries.Find(e => !e.AiOnly && e.Data.HasSunroof == sunroof) ?? entries.Find(e => !e.AiOnly) ?? (entries.Count > 0 ? entries[0] : null);
        var pieces = new List<ModPiece>();
        void Check(ModPart part, byte value)
        {
            var id = entry != null ? IdOf(entry, part, value, true) : 0;
            if (id != 0 ? OriginalCars.Has(part, (int)model, chassis, value, id) : OriginalCars.Has(part, (int)model, chassis, value))
                return;
            pieces.Add(new ModPiece { Part = part, Model = (ushort)model, Chassis = chassis, Value = value, Id = id != 0 ? IdOf(entry, part, value, false) : 0 });
        }
        Check(ModPart.Car, 0);
        if (front != chassis)
            Check(ModPart.Front, front);
        if (engine != 0)
            Check(ModPart.Engine, engine);
        return pieces.ToArray();
    }

    // the game turns down a build with a chassis number that isn't in its list, also when a mod did add that car or front end
    [HarmonyPatch(typeof(NetCarBuilds), nameof(NetCarBuilds.ToConfig))]
    private static class NumbersOutsideTheList
    {
        private static void Prefix(NetCarBuild __0, ModelType __1, out (byte Chassis, byte Front) __state)
        {
            __state = default;
            if (__0 == null)
                return;
            byte chassis = __0.Chassis, front = __0.FrontEndChassis;
            if (Enum.IsDefined(typeof(ChassisType), (ChassisType)chassis) && Enum.IsDefined(typeof(ChassisType), (ChassisType)front) || Entries(__1, chassis).Count == 0)
                return;
            __state = (chassis, front);
            if (!Enum.IsDefined(typeof(ChassisType), (ChassisType)chassis))
                __0.Chassis = (byte)ChassisType.generic;
            if (!Enum.IsDefined(typeof(ChassisType), (ChassisType)front))
                __0.FrontEndChassis = (byte)ChassisType.generic;
        }

        private static void Postfix(NetCarBuild __0, (byte Chassis, byte Front) __state, CarConfig __result)
        {
            if (__state == default)
                return;
            __0.Chassis = __state.Chassis;
            __0.FrontEndChassis = __state.Front;
            if (__result == null)
                return;
            __result.Chassis = (ChassisType)__state.Chassis;
            if (__result.Body is { } body)
            {
                var front = __state.Front == 0 ? __state.Chassis : __state.Front;
                body.HasFrontEndSwap = front != __state.Chassis;
                body.FrontEndSwapChassis = (ChassisType)front;
            }
        }
    }
}
#endif
