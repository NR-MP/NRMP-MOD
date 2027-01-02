using System;
using System.Collections.Generic;
#if GAME_ONLINE
using BepInEx.Configuration;
using BepInEx.Logging;
using PlanetJem.GameCamera;
using PlanetJem.Input;
using PlanetJem.UI.Hints;
using UnityEngine;
#endif

namespace NightRunnersMP;

public enum RidePhase : byte
{
    None,
    Ask,
    Riding,
    // the driver's side
    Accept,
}

public struct RideState
{
    public RidePhase Phase;
    public byte Other;

    public byte[] Write() => Phase == RidePhase.None ? Array.Empty<byte>() : new[] { (byte)Phase, Other };

    public static RideState Read(byte[] blob) =>
        blob == null || blob.Length < 2 || blob[0] > (byte)RidePhase.Accept ? default : new RideState { Phase = (RidePhase)blob[0], Other = blob[1] };
}

#if GAME_ONLINE
internal sealed class Ride
{
    private const float ReachMetres = 3.5f;
    private const float WalkedOffMetres = 12f;
    private const float AskSeconds = 25f;
    private const float AcceptSeconds = 15f;
    private const float LookEvery = 0.2f;

    private static ConfigEntry<bool> _enabled;

    private readonly ManualLogSource _log;
    private readonly Dictionary<byte, Remote> _remotes;
    private readonly FreeWalk _walk;
    private readonly Spectate _spectate;
    private readonly Action<string> _notice;
    private RideState _state;
    private bool _changed;
    private float _until;
    private Remote _near;
    private float _nextLook;
    private byte _me;
    private RCC_CarControllerV3 _parked;
    private Il2CppSystem.IDisposable _hint;
    private string _hinted;
    private bool _pressed;

    private Transform _seat;
    private Transform _seatWas;
    private DrivingCamera _camera;
    private DrivingCameraMode _modeWas;
    private GameObject _seatOf;
    private float _side = -1f;

    public Func<Remote, bool> Indoors = _ => false;

    public string Banner { get; private set; }

    // the same key gets me out of my own car
    public bool Asked { get; private set; }

    public static void Install(ConfigFile config) =>
        _enabled = config.Bind("Passenger", "Enabled", true, "Ride along in other players' cars and let them ride in yours. On foot, stand next to a car to ask.");

    public Ride(ManualLogSource log, Dictionary<byte, Remote> remotes, FreeWalk walk, Spectate spectate, Action<string> notice)
    {
        _log = log;
        _remotes = remotes;
        _walk = walk;
        _spectate = spectate;
        _notice = notice;
    }

    public bool TakeBlob(out byte[] blob)
    {
        blob = _changed ? _state.Write() : null;
        _changed = false;
        return blob != null;
    }

    public void Reset()
    {
        if (_state.Phase == RidePhase.Riding)
            _spectate.Stop(null);
        Stand();
        _changed = _state.Phase != RidePhase.None;
        _state = default;
        _near = null;
        Asked = false;
        Banner = null;
        Hint(null);
    }

    public IEnumerable<(byte Passenger, byte Driver)> Seated()
    {
        if (_state.Phase == RidePhase.Riding && _spectate.Riding)
            yield return (_me, _state.Other);
        foreach (var remote in _remotes.Values)
        {
            if (remote.Ride.Phase != RidePhase.Riding)
                continue;
            var driver = remote.Ride.Other;
            var theirs = driver == _me ? _state : _remotes.TryGetValue(driver, out var other) ? other.Ride : default;
            if (theirs.Phase == RidePhase.Accept && theirs.Other == remote.Id)
                yield return (remote.Id, driver);
        }
    }

    // free = nothing else is going on that a ride would get in the way of
    public void Tick(RCC_CarControllerV3 car, byte me, bool free, bool blocked)
    {
        _me = me;
        Banner = null;
        Asked = false;
        var key = !blocked && GodConstant.Instance is { gameIsPaused: false };
        switch (_state.Phase)
        {
            case RidePhase.None:
                Idle(car, _enabled.Value && free, key);
                break;
            case RidePhase.Ask:
                Asking(car, _enabled.Value && free);
                break;
            case RidePhase.Riding:
                Riding(car, key);
                break;
            case RidePhase.Accept:
                Driving(free);
                break;
        }
        _pressed = false;
        if (_state.Phase != RidePhase.Riding && _parked != null && !_spectate.Active)
        {
            var stepped = _spectate.TakeExit(car, out var at, out var turn) && _parked == car && _walk.StepOut(car, at, turn, _side);
            if (_parked == car && !stepped && !_walk.Out)
                _parked.SetCanControl(true);
            _parked = null;
        }
    }

    private void Idle(RCC_CarControllerV3 car, bool free, bool key)
    {
        if (!free || car == null)
        {
            Hint(null);
            return;
        }
        if (_walk.Out)
        {
            if (Time.unscaledTime >= _nextLook || _near?.Body == null)
            {
                _nextLook = Time.unscaledTime + LookEvery;
                _near = _walk.AtCar ? null : Nearest();
            }
            Hint(_near != null ? $"ASK {_near.Tag} FOR A RIDE" : null, InputActionId.WalkConfirm);
            if (_near == null || !Pressed(key, InputActionId.WalkConfirm))
                return;
            _until = Time.unscaledTime + AskSeconds;
            Set(RidePhase.Ask, _near.Id);
            return;
        }
        var asker = Asker();
        Asked = asker != null;
        // the same key goes through the door
        var door = asker != null && FreeWalk.AtEntrance(car);
        Hint(asker != null && !door ? "LET THEM IN" : null, InputActionId.DriveInteract);
        if (asker == null)
            return;
        Banner = door ? $"{asker.Tag} WANTS TO RIDE WITH YOU, MOVE AWAY FROM THE ENTRANCE FIRST" : $"{asker.Tag} WANTS TO RIDE WITH YOU, DRIVE OFF TO SAY NO";
        if (door)
            return;
        if (!Pressed(key, InputActionId.DriveInteract))
            return;
        _until = Time.unscaledTime + AcceptSeconds;
        Set(RidePhase.Accept, asker.Id);
    }

    private void Asking(RCC_CarControllerV3 car, bool free)
    {
        Hint(null);
        if (!_remotes.TryGetValue(_state.Other, out var driver))
        {
            Set(RidePhase.None);
            return;
        }
        if (!free || !_walk.Out || car == null)
        {
            Set(RidePhase.None);
            return;
        }
        if (driver.Body == null || (driver.Body.transform.position - _walk.Feet).sqrMagnitude > WalkedOffMetres * WalkedOffMetres)
        {
            _notice($"No ride with {driver.Tag}, their car is too far away");
            Set(RidePhase.None);
            return;
        }
        if (driver.Ride.Phase == RidePhase.Accept && driver.Ride.Other == _me)
        {
            _walk.GetIn("riding along");
            if (!_spectate.StartRide(driver, car))
            {
                Set(RidePhase.None);
                return;
            }
            _parked = car;
            Set(RidePhase.Riding, driver.Id);
            return;
        }
        if (Time.unscaledTime >= _until)
        {
            _notice($"{driver.Tag} didn't answer");
            Set(RidePhase.None);
            return;
        }
        Banner = $"ASKED {driver.Tag} FOR A RIDE";
    }

    private void Riding(RCC_CarControllerV3 car, bool key)
    {
        if (!_spectate.Active || _spectate.Target == null || _spectate.Target.Id != _state.Other)
        {
            Set(RidePhase.None);
            return;
        }
        var driver = _spectate.Target;
        if (Indoors(driver))
        {
            _spectate.Stop($"{driver.Tag} went inside, you got out at the door");
            Set(RidePhase.None);
            return;
        }
        if (driver.Ride.Phase != RidePhase.Accept || driver.Ride.Other != _me)
        {
            _spectate.Stop($"{driver.Tag} ended the ride");
            Set(RidePhase.None);
            return;
        }
        if (driver.Racing)
        {
            _spectate.Stop($"{driver.Tag} is going to race");
            Set(RidePhase.None);
            return;
        }
        if (car != null && car.canControl)
            car.SetCanControl(false);
        Sit(car, driver);
        Hint("GET OUT", InputActionId.DriveInteract);
        if (!Pressed(key, InputActionId.DriveInteract))
            return;
        _spectate.Stop($"You got out of {driver.Tag}'s car");
        Set(RidePhase.None);
    }

    private void Driving(bool free)
    {
        Hint(null);
        if (!_remotes.TryGetValue(_state.Other, out var passenger))
        {
            Set(RidePhase.None);
            return;
        }
        var theirs = passenger.Ride;
        var seated = theirs.Phase == RidePhase.Riding && theirs.Other == _me;
        if (seated)
            _until = float.MaxValue;
        var coming = theirs.Phase == RidePhase.Ask && theirs.Other == _me && Time.unscaledTime < _until;
        var inside = GodConstant.Instance?.scene_currentType is GodConstant.Scene_currentType.GARAGE or GodConstant.Scene_currentType.STORAGE or GodConstant.Scene_currentType.MEETSPOT;
        if (_walk.Out || inside || !_enabled.Value || !seated && (!coming || !free))
        {
            if (_until == float.MaxValue)
                _notice(_walk.Out ? $"You got out, so did {passenger.Tag}" : $"{passenger.Tag} got out");
            Set(RidePhase.None);
        }
    }

    // the game's own cockpit view, looking from the other seat
    private void Sit(RCC_CarControllerV3 car, Remote driver)
    {
        var camera = DrivingCamera.Current;
        if (camera == null || car == null || !_spectate.Riding || driver.Body == null)
            return;
        if (_seat == null || _camera != camera || _seatOf != driver.Body)
        {
            var local = driver.Body.GetComponent<CarLocalCustom>();
            var eye = local != null ? local.camera_fpscam : null;
            if (eye == null)
                return;
            var first = _seat == null || _camera != camera;
            if (first)
            {
                Stand();
                _camera = camera;
                _seatWas = camera.cockpitCam_;
                _modeWas = camera.mode_;
                _seat = new GameObject("nrmp passenger eye").transform;
                View(DrivingCameraMode.Cockpit);
            }
            _seatOf = driver.Body;
            var body = driver.Body.transform;
            var at = body.InverseTransformPoint(eye.position);
            var turn = Quaternion.Inverse(body.rotation) * eye.rotation;
            _seat.SetParent(car.transform, false);
            _seat.localPosition = new Vector3(-at.x, at.y, at.z);
            _side = at.x > 0f ? -1f : 1f;
            _seat.localRotation = new Quaternion(turn.x, -turn.y, -turn.z, turn.w);
            _log.LogInfo($"Ride: sitting at {_seat.localPosition} in {driver.Tag}'s car, their driver looks from {at}");
        }
        if (camera.cockpitCam_ != _seat)
            camera.cockpitCam_ = _seat;
    }

    private void View(DrivingCameraMode mode)
    {
        _camera.mode_ = mode;
        _camera.modeSlot_ = (int)mode;
    }

    private void Stand()
    {
        if (_camera != null && _seat != null)
        {
            if (_camera.cockpitCam_ == _seat)
                _camera.cockpitCam_ = _seatWas;
            View(_modeWas);
        }
        if (_seat != null)
            UnityEngine.Object.Destroy(_seat.gameObject);
        _seat = null;
        _camera = null;
        _seatOf = null;
    }

    private Remote Nearest()
    {
        Remote best = null;
        var closest = ReachMetres * ReachMetres;
        foreach (var remote in _remotes.Values)
        {
            var body = remote.Body;
            if (remote.IsBot || body == null || !body.activeInHierarchy || remote.Racing || remote.Spectating || _walk.OutOf(remote.Id) || Taken(remote))
                continue;
            var away = (body.transform.position - _walk.Feet).sqrMagnitude;
            if (away >= closest)
                continue;
            closest = away;
            best = remote;
        }
        return best;
    }

    private bool Taken(Remote driver)
    {
        if (driver.Ride.Phase != RidePhase.None)
            return true;
        foreach (var remote in _remotes.Values)
            if (remote.Ride.Phase == RidePhase.Riding && remote.Ride.Other == driver.Id)
                return true;
        return false;
    }

    private Remote Asker()
    {
        foreach (var remote in _remotes.Values)
            if (remote.Ride.Phase == RidePhase.Ask && remote.Ride.Other == _me)
                return remote;
        return null;
    }

    private bool Pressed(bool key, InputActionId action) => _pressed || key && GameInput.Released(action);

    private void Set(RidePhase phase, byte other = 0)
    {
        if (_state.Phase == RidePhase.Riding && phase != RidePhase.Riding)
            Stand();
        _log.LogInfo($"Ride: {_state.Phase} to {phase}{(phase != RidePhase.None ? $" with slot {other}" : "")}");
        _state = new RideState { Phase = phase, Other = other };
        _changed = true;
        Hint(null);
    }

    private void Hint(string text, InputActionId action = InputActionId.None)
    {
        if (text == _hinted)
            return;
        _hinted = text;
        _hint?.Dispose();
        _hint = text == null ? null : UIHints.OpenPinnedHints(OnlineScreen.Pack(new UIHintAction(text, action, InputTrigger.Released)));
    }

    // for the test rig: press, view <mode>, anything else says how it stands
    public string Test(string what)
    {
        if (what == "press")
            _pressed = true;
        else if (what.StartsWith("view:") && _camera != null)
            View((DrivingCameraMode)int.Parse(what[5..]));
        var text = $"{_state.Phase} with {_state.Other}, near {_near?.Tag ?? "nobody"}, hint {_hinted ?? "none"}, banner {Banner ?? "none"}, spectate {_spectate.Active}, seat {(_seat != null ? _seat.position.ToString() : "none")}, view {(_camera != null ? _camera.mode_.ToString() : "own")}";
        foreach (var remote in _remotes.Values)
            text += $" | {remote.Id} {remote.Ride.Phase} with {remote.Ride.Other}";
        return text;
    }
}
#endif
