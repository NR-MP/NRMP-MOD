#if GAME_ONLINE
using System;
using BepInEx.Logging;
using NightRunnersMP.Shared;
using PlanetJem.Multiplayer;
using PlanetJem.Net;
using PlanetJem.Races;
using UnityEngine;

namespace NightRunnersMP;

// in a race's ending both racers' games put their own car on the same spot.
// the other one goes to the spot the game has for a npc opponent
internal sealed class EndingCar
{
    private const double SaySeconds = 0.1;

    private readonly ManualLogSource _log;
    private raceSpot_startObject _spot;
    private Vector3 _up;
    private Quaternion _turn;
    private bool _seated;
    private bool _failed;
    private double _said;
    private byte _left = Protocol.NoSlot;

    public EndingCar(ManualLogSource log) => _log = log;

    public byte Slot { get; private set; } = Protocol.NoSlot;

    // the ending is kilometres from the finish and the results take a player's car off the road,
    // the game would drop the car before it's needed
    public byte Rival { private get; set; } = Protocol.NoSlot;

    public void Hold(byte slot, raceSpot_startObject spot)
    {
        if (slot == Slot || slot == Protocol.NoSlot || spot == null || spot.outro_playerSpot == null || spot.outro_opponentTargetSpot == null)
            return;
        Release();
        Slot = slot;
        _spot = spot;
    }

    public void Release()
    {
        Slot = Protocol.NoSlot;
        _spot = null;
        _seated = _failed = false;
        _said = 0.0;
    }

    public void Gone(byte slot)
    {
        if (slot == _left)
            _left = Protocol.NoSlot;
        if (slot == Slot)
            Release();
    }

    public bool Withhold(byte slot, NetMessageType type)
    {
        if (type == NetMessageType.CarSpawn && slot == _left)
            _left = Protocol.NoSlot;
        if (type == NetMessageType.CarState)
            return slot == Slot && !_failed;
        if (type != NetMessageType.CarDespawn || slot != Slot && slot != Rival)
            return false;
        _left = slot;
        return true;
    }

    // has to run before the game places the cars, Tick after
    public void Prepare(NetCars cars, double session)
    {
        if (_left != Protocol.NoSlot && _left != Slot && _left != Rival)
        {
            cars.RemoveNetCar(new PlayerSlot(_left));
            _left = Protocol.NoSlot;
        }
        if (Of(cars, Rival) is { } rival)
            rival.OutOfRangeSince = double.NaN;
        if (Slot == Protocol.NoSlot || _failed)
            return;
        try
        {
            Say(cars, session);
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    public void Tick(NetCars cars)
    {
        if (Slot == Protocol.NoSlot || _failed || _spot == null || Of(cars, Slot)?.Car is not { } car || car == null)
            return;
        try
        {
            var (at, facing) = Mark();
            var body = car.transform;
            if (!_seated)
            {
                _seated = true;
                body.SetPositionAndRotation(at, facing);
                RaceCarPhysics.SnapOntoSurface(car);
                _up = Quaternion.Inverse(facing) * (body.position - at);
                _turn = Quaternion.Inverse(facing) * body.rotation;
                _log.LogInfo($"Race ending: slot {Slot} stands {Vector3.Distance(at, _spot.outro_playerSpot.position):0.0} m from the other car's spot");
            }
            body.SetPositionAndRotation(at + facing * _up, facing * _turn);
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    private void Fail(Exception e)
    {
        _log.LogWarning($"Race ending: the other car stays where the game has it: {e}");
        _failed = true;
    }

    private static NetCar Of(NetCars cars, byte slot) => slot < cars.netCars_.Length ? cars.netCars_[slot] : null;

    private void Say(NetCars cars, double session)
    {
        var held = Of(cars, Slot);
        if (_spot == null || held == null)
        {
            Release();
            return;
        }
        if (held.RaceHidden)
            cars.SetRaceHidden(new PlayerSlot(Slot), false);
        if (session - _said < SaySeconds)
            return;
        var known = NetCars.LocalCar(out _);
        if (known == null)
            known = held.Car;
        if (known == null)
            return;
        _said = session;
        var (at, facing) = Mark();
        var scene = NetCars.LocalScene();
        NetCars.Capture(known, scene, SessionClock.ToMs(session), 0, out var here);
        var away = at + facing * _up - known.transform.position;
        var turn = facing * (_seated ? _turn : Quaternion.identity);
        var state = held.Interpolator.TryGetNewest(out var newest, out _) ? newest : here;
        state.Time = here.Time;
        state.Scene = scene;
        state.Position = new Vector3d(here.Position.X + away.x, here.Position.Y + away.y, here.Position.Z + away.z);
        state.Rotation = new Il2CppSystem.Numerics.Quaternion(turn.x, turn.y, turn.z, turn.w);
        state.Velocity = default;
        state.AngularVelocity = default;
        state.Gas = 0f;
        state.Flags &= ~CarStateFlags.Placing;
        held.Interpolator.Add(ref state, session);
        held.LastPosition = state.Position;
        held.Scene = scene;
        held.HasState = true;
    }

    private (Vector3 At, Quaternion Facing) Mark()
    {
        var beside = _spot.outro_opponentTargetSpot.transform;
        var forward = beside.forward;
        // the game rolls its opponent in until it's level with the player
        return (Ground(beside.position - forward * Vector3.Dot(forward, beside.position - _spot.outro_playerSpot.position)), beside.rotation);
    }

    private static Vector3 Ground(Vector3 point) =>
        Physics.Raycast(point + Vector3.up * 2f, Vector3.down, out var hit, 12f, RCC_Settings.Instance.ai_roadLayers.value, QueryTriggerInteraction.Ignore) ? hit.point : point;
}
#endif
