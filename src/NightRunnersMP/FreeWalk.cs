#if GAME_ONLINE
using System;
using BepInEx.Configuration;
using BepInEx.Logging;
using NightRunnersMP.Shared;
using PlanetJem.Input;
using PlanetJem.Multiplayer;
using PlanetJem.UI.Hints;
using PlanetJem.Walk;
using UnityEngine;
using Num = System.Numerics;

namespace NightRunnersMP;

// the game only has a walker inside a PA and in the garage, and only sends and shows people on foot inside a PA.
// this keeps a copy of that walker for the road and shows the others with the game's own figures
internal sealed class FreeWalk
{
    // not one of the game's NetMessageType
    public const byte Packet = 0xF0;
    // older mods send 24 bytes, without the time
    private const int OldPacketBytes = 24;
    private const int PacketBytes = 28;
    private const float StoppedKmh = 1.5f;
    private const float DoorSide = 1.5f;
    private const float ReachCar = 3f;
    private const float MovingEvery = 0.1f;
    private const float IdleEvery = 1f;
    private const float StaleSeconds = 4f;
    // what the game counts as moving when it sends its own people on foot
    private const float MovedSpeed = 0.05f;
    private const float MovedMetres = 0.02f;
    private const float MovedDegrees = 1f;
    private const float FallBelowCar = 40f;
    private const float RebuildGap = 1f;

    public static ConfigEntry<bool> Enabled;
    public static bool Forced;

    private readonly ManualLogSource _log;
    private readonly Action<byte[], int, bool> _send;
    private readonly Func<Vector3, Num.Vector3> _toWorld;
    private readonly Func<Num.Vector3, Vector3> _toLocal;
    private readonly Func<ushort> _scene;
    private readonly byte[] _out = new byte[PacketBytes];
    private readonly Walker[] _others = new Walker[Protocol.MaxRoomPlayers];

    private GameObject _holder;
    private GameObject _anchor;
    private LocalController _walker;
    private WalkBody _body;
    private bool _fromGarage;
    private float _nextLook;
    private RCC_CarControllerV3 _car;
    private bool _onFoot;
    private Il2CppSystem.IDisposable _hint;
    private Hint _shown;
    private float _nextSend;
    private Vector3 _sentFeet;
    private float _sentYaw;
    private bool _sentMoving;
    private bool _showing;
    private bool _noSettings;

    private enum Hint
    {
        None,
        GetOut,
        GetIn,
    }

    private sealed class Walker
    {
        public bool On;
        public ushort Scene;
        public AvatarModelId Model;
        public double SeenAt;
        public uint Ms;
        public bool Logged;
        public readonly NetAvatars.Remote Track = new();
        public readonly GameSmoother Smoother;

        public Walker() => Smoother = new GameSmoother(Track.Interpolator, spins: false);
    }

    // the game throws the car away on the way into a garage
    public bool Out => _onFoot;

    public Vector3 Feet => _walker.transform.position;

    public bool AtCar => _shown == Hint.GetIn;

    public bool OutOf(byte slot) => slot < _others.Length && _others[slot] is { On: true };
    private static bool On => Enabled.Value || Forced;

    public string Test(string what, RCC_CarControllerV3 car)
    {
        switch (what)
        {
            case "on":
                Forced = true;
                break;
            case "out":
                if (!Out && car != null && _walker != null)
                {
                    car.KillEngine();
                    GetOut(car);
                }
                break;
            case "in":
                GetIn("test");
                break;
        }
        var text = $"{(On ? "on" : "off")}, {(Out ? "on foot" : "in the car")}, walker {(_walker == null ? "none" : _fromGarage ? "from the garage" : "from a PA")}, hint {_shown}";
        if (Out)
            text += $", feet {_walker.transform.position}, body {(_body != null && _body.HasBody ? "built" : "none")}, input {_walker.CanProcessInput}, car control {_car.canControl}, engine {_car.engineRunning}";
        for (var slot = 0; slot < _others.Length; slot++)
            if (_others[slot] is { On: true } other)
                text += $" | slot {slot} on foot, scene {other.Scene}, crew {other.Model.Crew} model {other.Model.Index}";
        return text;
    }

    public FreeWalk(ManualLogSource log, Action<byte[], int, bool> send, Func<Vector3, Num.Vector3> toWorld, Func<Num.Vector3, Vector3> toLocal, Func<ushort> scene)
    {
        _log = log;
        _send = send;
        _toWorld = toWorld;
        _toLocal = toLocal;
        _scene = scene;
    }

    public void Tick(RCC_CarControllerV3 car, bool busy)
    {
        if (!On)
            return;
        try
        {
            var god = GodConstant.Instance;
            if (god == null)
                return;
            Keep(god);
            var road = god.scene_currentType == GodConstant.Scene_currentType.FREEROAM;
            if (Out)
            {
                if (!road || car == null || _car == null || car.Pointer != _car.Pointer || busy)
                    GetIn(road ? "the car or the game moved on" : "left the road", road);
                else
                    Walk(god);
                return;
            }
            var can = road && _walker != null && car != null && !busy && !god.gameIsPaused && !car.engineRunning && Mathf.Abs(car.speed) < StoppedKmh && !AtEntrance(car);
            Show(can ? Hint.GetOut : Hint.None);
            if (can && GameInput.Released(InputActionId.DriveInteract))
                GetOut(car);
        }
        catch (Exception e)
        {
            _log.LogError($"Free walk: {e}");
            Forced = false;
            Enabled.Value = false;
        }
    }

    // the PA's walker is the plain one, the garage's is there from the first minute
    private void Keep(GodConstant god)
    {
        if (Out || Time.unscaledTime < _nextLook || _walker != null && !_fromGarage)
            return;
        _nextLook = Time.unscaledTime + 1f;
        var type = god.scene_currentType;
        if (type != GodConstant.Scene_currentType.MEETSPOT && (type != GodConstant.Scene_currentType.GARAGE || _walker != null))
            return;
        foreach (var found in UnityEngine.Object.FindObjectsOfType<LocalController>(true))
        {
            if (_walker != null && found.Pointer == _walker.Pointer || !found.gameObject.scene.IsValid() || found.gameObject.scene.name == "DontDestroyOnLoad")
                continue;
            if (_holder == null)
            {
                _holder = new GameObject("NRMP walker shelf");
                _holder.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(_holder);
            }
            if (_walker != null)
                UnityEngine.Object.Destroy(_walker.gameObject);
            // under a switched off parent nothing on the copy wakes up until it is used
            var copy = UnityEngine.Object.Instantiate(found.gameObject, _holder.transform);
            copy.name = "NRMP road walker";
            _walker = copy.GetComponent<LocalController>();
            _body = copy.GetComponentInChildren<WalkBody>(true);
            _fromGarage = type == GodConstant.Scene_currentType.GARAGE;
            foreach (var rescue in copy.GetComponentsInChildren<GaragePlayerFallRescue>(true))
                UnityEngine.Object.Destroy(rescue);
            // the source's built figure comes along, the copy builds its own and never animates this one
            var stale = 0;
            foreach (var figure in copy.GetComponentsInChildren<CharacterAvatar>(true))
            {
                UnityEngine.Object.Destroy(figure.gameObject);
                stale++;
            }
            _log.LogInfo($"Free walk: kept a copy of the {(_fromGarage ? "garage" : "PA")} walker from {found.gameObject.scene.name}{(stale > 0 ? $", without the {stale} built figure(s) on it" : "")}{(_body == null ? ", it has no body" : "")}");
            return;
        }
    }

    // out of someone else's car, mine is parked nearby
    public bool StepOut(RCC_CarControllerV3 car, Vector3 at, Quaternion turn, float side)
    {
        if (!On || Out || _walker == null || car == null || GodConstant.Instance?.scene_currentType != GodConstant.Scene_currentType.FREEROAM)
            return false;
        if (car.engineRunning)
            car.KillEngine();
        if (Physics.Raycast(at + Vector3.up, turn * Vector3.right * side, out var wall, DoorSide + 0.5f, ~0, QueryTriggerInteraction.Ignore) && wall.rigidbody == null)
            side = -side;
        GetOut(car, at, turn, side);
        return true;
    }

    private void GetOut(RCC_CarControllerV3 car) => GetOut(car, car.transform.position, car.transform.rotation, 1f);

    private void GetOut(RCC_CarControllerV3 car, Vector3 at, Quaternion turn, float side)
    {
        _anchor ??= Shelved("NRMP walker spot");
        var spot = at + turn * Vector3.right * (DoorSide * side) + Vector3.up * 0.5f;
        // feet on whatever is under the door, not on the car's height
        if (Physics.Raycast(spot + Vector3.up, Vector3.down, out var hit, 4f, ~0, QueryTriggerInteraction.Ignore) && hit.collider.GetComponentInParent<RCC_CarControllerV3>() == null)
            spot.y = hit.point.y + 0.1f;
        _anchor.transform.SetPositionAndRotation(spot, Quaternion.Euler(0f, turn.eulerAngles.y, 0f));

        _car = car;
        _onFoot = true;
        car.SetCanControl(false);
        car.carLocal?.SetDriverVisible(false);
        var walker = _walker.gameObject;
        if (walker.transform.parent != null)
        {
            walker.transform.SetParent(null, false);
            UnityEngine.Object.DontDestroyOnLoad(walker);
        }
        _walker.SetActive(true);
        _walker.Teleport(_anchor.transform);
        _walker.SetFrozen(false);
        _walker.SetVirtualCameraEnabled(true);
        Gauges(false);
        _nextSend = 0f;
        _log.LogInfo($"Free walk: out of the car at {spot}, the car takes no input");
    }

    private void Walk(GodConstant god)
    {
        if (_car.canControl)
            _car.SetCanControl(false);
        var feet = _walker.transform.position;
        var car = _car.transform.position;
        if (feet.y < car.y - FallBelowCar)
        {
            _log.LogWarning("Free walk: fell through the map, back at the car");
            _walker.Teleport(_anchor.transform);
            _walker.SetFrozen(false);
            return;
        }
        var near = (feet - car).sqrMagnitude < ReachCar * ReachCar && !god.gameIsPaused;
        Show(near ? Hint.GetIn : Hint.None);
        if (near && GameInput.Released(InputActionId.WalkConfirm))
        {
            GetIn("asked");
            return;
        }
        if (_body == null || !_body.HasBody)
            return;
        var velocity = _body.PlanarVelocity;
        var at = _body.FeetPosition;
        var yaw = _body.Yaw;
        var moving = velocity.sqrMagnitude > MovedSpeed * MovedSpeed;
        var changed = moving || _sentMoving || (at - _sentFeet).sqrMagnitude > MovedMetres * MovedMetres || Mathf.Abs(Mathf.DeltaAngle(yaw, _sentYaw)) > MovedDegrees;
        if (Time.unscaledTime < (changed ? _nextSend - IdleEvery + MovingEvery : _nextSend))
            return;
        _nextSend = Time.unscaledTime + IdleEvery;
        _sentFeet = at;
        _sentYaw = yaw;
        _sentMoving = moving;
        Send(true, at, yaw, velocity, _body.ModelId);
    }

    // a PA gate, a garage door and a gas station take the same key
    public static bool AtEntrance(RCC_CarControllerV3 car) => AtEntrance(car.transform.position);

    public static bool AtEntrance(Vector3 at)
    {
        var entrances = changeScene.enabledEntrances_;
        for (var i = 0; entrances != null && i < entrances.Count; i++)
            if (entrances[i] != null && entrances[i].Contains(at))
                return true;
        return false;
    }

    public void GetIn(string why, bool drive = true)
    {
        if (!Out)
            return;
        Show(Hint.None);
        try
        {
            _walker.SetVirtualCameraEnabled(false);
            _walker.SetActive(false);
            if (_car != null)
            {
                // off the road the game has already decided who drives
                if (drive)
                    _car.SetCanControl(true);
                _car.carLocal?.SetDriverVisible(true);
            }
            Gauges(true);
        }
        finally
        {
            _car = null;
            _onFoot = false;
        }
        Send(false, default, 0f, default, default);
        _log.LogInfo($"Free walk: back in the car ({why})");
    }

    private static GameObject Shelved(string name)
    {
        var made = new GameObject(name);
        UnityEngine.Object.DontDestroyOnLoad(made);
        return made;
    }

    private static void Gauges(bool shown)
    {
        var dash = GodConstant.Instance?.UI_Data;
        if (dash == null)
            return;
        dash.uigauges = shown;
        var gauges = dash.ui_displayGauges;
        for (var i = 0; gauges != null && i < gauges.Count; i++)
            if (gauges[i] != null)
                gauges[i].gameObject.SetActive(shown);
    }

    private void Show(Hint hint)
    {
        if (hint == _shown)
            return;
        _shown = hint;
        _hint?.Dispose();
        _hint = null;
        if (hint == Hint.None)
            return;
        var action = hint == Hint.GetOut
            ? new UIHintAction("GET OUT", InputActionId.DriveInteract, InputTrigger.Released)
            : new UIHintAction("GET IN", InputActionId.WalkConfirm, InputTrigger.Released);
        _hint = UIHints.OpenPinnedHints(OnlineScreen.Pack(action));
    }

    private unsafe void Send(bool on, Vector3 feet, float yaw, Vector3 velocity, AvatarModelId model)
    {
        var world = _toWorld(feet);
        fixed (byte* start = _out)
        {
            start[0] = Packet;
            start[1] = (byte)(on ? 1 : 0);
            start[2] = (byte)model.Crew;
            start[3] = model.Index;
            *(ushort*)(start + 4) = _scene();
            *(ushort*)(start + 6) = (ushort)(Mathf.Repeat(yaw, 360f) * 100f);
            *(float*)(start + 8) = world.X;
            *(float*)(start + 12) = world.Y;
            *(float*)(start + 16) = world.Z;
            *(short*)(start + 20) = (short)Mathf.Clamp(velocity.x * 100f, short.MinValue, short.MaxValue);
            *(short*)(start + 22) = (short)Mathf.Clamp(velocity.z * 100f, short.MinValue, short.MaxValue);
            *(uint*)(start + 24) = (uint)(Time.realtimeSinceStartupAsDouble * 1000.0);
        }
        _send(_out, PacketBytes, !on);
    }

    public unsafe void Read(byte from, byte[] data, int offset, int length)
    {
        if (length < OldPacketBytes || from >= _others.Length)
            return;
        var walker = _others[from] ??= new Walker();
        var now = Time.realtimeSinceStartupAsDouble;
        fixed (byte* start = &data[offset])
        {
            var on = start[1] != 0;
            var ms = length >= PacketBytes ? *(uint*)(start + 24) : (uint)(now * 1000.0);
            // getting in goes reliable and can overtake a step
            if (ms <= walker.Ms && now - walker.SeenAt < StaleSeconds)
                return;
            walker.Ms = ms;
            if (!on)
            {
                if (walker.On)
                    _log.LogInfo($"Free walk: slot {from} is back in the car");
                walker.On = false;
                return;
            }
            var to = new Num.Vector3(*(float*)(start + 8), *(float*)(start + 12), *(float*)(start + 16));
            var yaw = *(ushort*)(start + 6) / 100f;
            if (!walker.On || now - walker.SeenAt > StaleSeconds)
                walker.Smoother.Clear();
            walker.Smoother.Push(new CarState
            {
                TimeMs = ms,
                Position = to,
                Rotation = Num.Quaternion.CreateFromAxisAngle(Num.Vector3.UnitY, yaw * Mathf.Deg2Rad),
                Velocity = new Num.Vector3(*(short*)(start + 20) / 100f, 0f, *(short*)(start + 22) / 100f),
            }, now);
            walker.Model = new AvatarModelId { Crew = start[2], Index = start[3] };
            walker.Scene = *(ushort*)(start + 4);
            walker.SeenAt = now;
            if (!walker.On)
                _log.LogInfo($"Free walk: slot {from} is on foot on the road as crew {start[2]} model {start[3]}");
            walker.On = true;
        }
    }

    public void Gone(byte slot)
    {
        if (slot >= _others.Length || _others[slot] == null)
            return;
        _others[slot].On = false;
        _others[slot].Ms = 0;
    }

    // nobody walks through my race's cutscenes
    public Func<bool> Cutscene = () => false;

    public Transform HeadOf(NetAvatars avatars, byte slot)
    {
        if (!_showing || slot >= _others.Length || _others[slot] is not { On: true })
            return null;
        var avatar = avatars.remotes_[slot]?.Avatar;
        return avatar != null && avatar.gameObject.activeSelf ? avatar.HeadAnchor : null;
    }

    // true when the road walkers were drawn here and the game's own pass, which hides everyone outside a PA, has to stay off
    public bool Draw(NetAvatars avatars, double now)
    {
        var god = GodConstant.Instance;
        var scene = _scene();
        var any = false;
        if (On && !Cutscene() && god != null && god.scene_currentType == GodConstant.Scene_currentType.FREEROAM)
        {
            foreach (var walker in _others)
            {
                if (walker == null || !walker.On)
                    continue;
                if (now - walker.SeenAt > StaleSeconds)
                    walker.On = false;
                else
                    any |= walker.Scene == scene;
            }
        }
        var remotes = avatars.remotes_;
        if (!any)
        {
            if (_showing)
            {
                for (var slot = 0; slot < remotes.Length; slot++)
                    Hide(remotes[slot], now);
                _showing = false;
            }
            return false;
        }
        _showing = true;
        var settings = _body != null ? _body.settings_ : null;
        if (settings == null)
        {
            if (!_noSettings)
                _log.LogWarning("Free walk: someone is on foot on the road, but this game has not been in the garage or a PA yet, so there is no figure to show");
            _noSettings = true;
            return true;
        }
        var camera = PlanetJem.GameCamera.CameraSystem.WorldCamera;
        if (camera == null)
            camera = Camera.main;
        var eye = camera != null ? camera.transform.position : Vector3.zero;
        for (var slot = 0; slot < remotes.Length && slot < _others.Length; slot++)
        {
            var remote = remotes[slot];
            var walker = _others[slot];
            if (remote == null)
                continue;
            if (walker == null || !walker.On || walker.Scene != scene)
            {
                Hide(remote, now);
                continue;
            }
            var avatar = remote.Avatar;
            if (avatar != null && avatar.ModelId != NetAvatars.ModelOf(settings, walker.Model))
            {
                UnityEngine.Object.Destroy(avatar.gameObject);
                remote.Avatar = avatar = null;
                remote.Version++;
                remote.Building = false;
            }
            if (avatar == null)
            {
                if (!remote.Building && now - remote.LastCreate > RebuildGap)
                {
                    remote.Model = walker.Model;
                    avatars.buildCts_ ??= new Il2CppSystem.Threading.CancellationTokenSource();
                    avatars.BuildAsync(remote, settings, now, avatars.buildCts_.Token);
                    _log.LogInfo($"Free walk: building the game's figure for slot {slot}");
                }
                continue;
            }
            if (!NetAvatars.Interpolate(walker.Track, now, out var at, out var yaw, out var velocity, out var speed))
                continue;
            var feet = _toLocal(new Num.Vector3((float)at.X, (float)at.Y, (float)at.Z));
            if (!avatar.gameObject.activeSelf)
            {
                avatar.gameObject.SetActive(true);
                avatar.SnapYaw(yaw);
                if (!walker.Logged)
                    _log.LogInfo($"Free walk: slot {slot} shown on foot at {feet}");
                walker.Logged = true;
            }
            if (camera != null)
                NetAvatars.Place(avatar, feet, yaw, velocity, speed, camera, eye);
            else
                avatar.transform.position = feet;
        }
        return true;
    }

    private static void Hide(NetAvatars.Remote remote, double now)
    {
        var avatar = remote?.Avatar;
        if (avatar != null && avatar.gameObject.activeSelf)
            NetAvatars.Hide(remote, now);
    }
}
#endif
