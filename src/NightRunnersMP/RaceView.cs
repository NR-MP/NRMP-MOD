#if GAME_ONLINE
using System;
using BepInEx.Logging;
using Il2CppInterop.Runtime;
using NightRunnersMP.Shared;
using PlanetJem.Multiplayer;
using PlanetJem.Net;

namespace NightRunnersMP;

// a race is a scene of its own to the game, so racers and everyone else on the same road don't see each other.
// states from the other side get my scene written in as they come in, collisions stay off
internal sealed class RaceView
{
    public const byte FirstRaceScene = 192;
    private const byte NowhereScene = 191;
    private const int StateScene = 7;
    private const int SpawnScene = 1;

    private readonly ManualLogSource _log;
    private readonly byte[] _real = new byte[Protocol.MaxRoomPlayers];
    private readonly bool[] _across = new bool[Protocol.MaxRoomPlayers];
    private readonly bool[] _hidden = new bool[Protocol.MaxRoomPlayers];
    private readonly System.Collections.Generic.List<NetCar> _swapped = new();
    private byte _mine;
    private byte _rival = Protocol.NoSlot;
    private bool _wired;

    // the scene bytes of two races don't say which map they're on
    public Func<byte, bool> SameRoad = _ => false;
    public Func<bool> Cutscene = () => false;
    // stays in view to the end of the race's ending, also when its player leaves the race first
    public Func<byte> Held = () => Protocol.NoSlot;

    public RaceView(ManualLogSource log) => _log = log;

    public byte RealScene(byte slot) => slot < _real.Length ? _real[slot] : (byte)0;

    public bool Across(int slot) => slot < _across.Length && _across[slot];

    public void Reset()
    {
        Array.Clear(_real, 0, _real.Length);
        Array.Clear(_across, 0, _across.Length);
        Array.Clear(_hidden, 0, _hidden.Length);
        _swapped.Clear();
        _mine = 0;
        _wired = false;
    }

    public void Forget(byte slot)
    {
        if (slot < _real.Length)
            _real[slot] = 0;
    }

    private bool Joins(byte slot, byte real) =>
        slot == Held() && _mine != 0 && real != 0
        || GameHooks.WatchScene == 0 && slot != _rival && _mine != 0 && _mine != NowhereScene && real != 0 && real != NowhereScene && real != _mine
        && (real >= FirstRaceScene || _mine >= FirstRaceScene) && SameRoad(slot);

    public unsafe void Read(byte slot, NetMessageType type, byte* data, int length)
    {
        var at = type == NetMessageType.CarState ? StateScene : SpawnScene;
        if (slot >= _real.Length || length <= at)
            return;
        _real[slot] = data[at];
        if (Joins(slot, data[at]))
            data[at] = _mine;
    }

    public void Tick(NetCars cars)
    {
        if (!_wired)
        {
            _wired = true;
            try
            {
                cars.Collisions.IsBlocked = DelegateSupport.ConvertDelegate<Il2CppSystem.Func<PlayerSlot, bool>>(new Func<PlayerSlot, bool>(slot => Across(slot.Value)));
            }
            catch (Exception e)
            {
                _log.LogError($"Race view: collisions with racers can't be switched off: {e.Message}");
            }
        }
        _mine = NetCars.LocalScene();
        // the game shows and hides my opponent itself
        _rival = _mine >= FirstRaceScene && GameHooks.Net?.Races.Current is { } race ? race.Other.Value : Protocol.NoSlot;
        var cutscene = Cutscene();
        var all = cars.netCars_;
        for (var slot = 0; slot < all.Length && slot < _real.Length; slot++)
        {
            var car = all[slot];
            var real = _real[slot];
            var across = car is { HasState: true } && Joins((byte)slot, real);
            if (across != _across[slot])
                _log.LogInfo($"Race view: slot {slot} {(across ? $"shows across scenes, theirs {real}, mine {_mine}" : "is back to the game's own scene check")}");
            _across[slot] = across;
            if (car is { HasState: true } && real != 0)
            {
                var shown = across ? _mine : real;
                if (car.Scene != shown)
                {
                    car.Scene = shown;
                    Rewrite(car, shown);
                }
            }
            var hide = across && cutscene && slot != Held();
            if (hide == _hidden[slot])
                continue;
            _hidden[slot] = hide;
            cars.SetRaceHidden(new PlayerSlot((byte)slot), hide);
        }
    }

    // someone standing still sends once a second, the states already here would keep them hidden that long
    private static unsafe void Rewrite(NetCar car, byte scene)
    {
        var buffer = car.Interpolator?.buffer_;
        if (buffer == null)
            return;
        var size = (int)IL2CPP.il2cpp_array_element_size(IL2CPP.il2cpp_object_get_class(buffer.Pointer));
        var first = (byte*)buffer.Pointer + 4 * IntPtr.Size;
        for (var index = 0; index < buffer.Length; index++)
            first[index * size + 6] = scene;
    }

    // their traffic isn't mine, the game must not hand my traffic to someone in a race
    public void Part(NetCars cars)
    {
        Join();
        var all = cars.netCars_;
        for (var slot = 0; slot < all.Length && slot < _across.Length; slot++)
        {
            if (!_across[slot] || all[slot] is not { } car)
                continue;
            car.Scene = _real[slot];
            _swapped.Add(car);
        }
    }

    public void Join()
    {
        foreach (var car in _swapped)
            car.Scene = _mine;
        _swapped.Clear();
    }
}
#endif
