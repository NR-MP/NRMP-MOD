using System;
using System.Collections.Generic;
using BepInEx.Logging;
using PlanetJem.Multiplayer;
using PlanetJem.Races;
using UnityEngine;
using Num = System.Numerics;

namespace NightRunnersMP;

// watching a race = my own car rides on the racer's, hidden and frozen. the game's camera, streaming and floating origin
// all follow the player car already, so nothing of the game's has to be told there's a spectator. fast travel gets me there and back
internal sealed class Spectate
{
    private const float SettleSeconds = 4.5f;
    private const float OverSeconds = 6f;
    private const float HideSeconds = 0.5f;
    private const float HomeMetres = 40f;
    private const float ReturnSeconds = 15f;
    private const float FadeSeconds = 0.4f;
    private const float ReadySeconds = 1f;
    private const float WaitSeconds = 45f;
    private const float LoadMetres = 100000f;

    private enum Step { Off, Going, Watching, Returning }

    private readonly ManualLogSource _log;
    private readonly Teleports _teleports;
    private readonly Teleports.Locate _locate;
    private readonly Func<Vector3, Num.Vector3> _toWorld;
    private readonly Func<Num.Vector3, Vector3> _toLocal;
    private readonly Dictionary<byte, Remote> _remotes;
    private readonly Action<string> _notice;

    private readonly List<Renderer> _hidden = new();
    private readonly List<Collider> _ghosted = new();
    private readonly List<Behaviour> _unlit = new();
    private Step _step;
    private Remote _target;
    private RCC_CarControllerV3 _car;
    private Rigidbody _body;
    private bool _wasKinematic;
    private RigidbodyInterpolation _wasSmoothed;
    private Num.Vector3 _home;
    private Quaternion _homeTurn;
    private float _settleAt;
    private float _overAt;
    private float _lostAt;
    private const float LostSeconds = 3f;
    private const float RideLostSeconds = 10f;
    private const float NearMetres = 60f;
    private const float JumpMetres = 60f;
    private const float JumpSeconds = 30f;
    private const float ParkGap = 7f;
    private const float ClearMetres = 5f;
    private const int TrailPoints = 80;
    private bool _passenger;
    private readonly List<(Num.Vector3 At, Quaternion Turn)> _trail = new();
    private readonly List<(Num.Vector3 At, Quaternion Turn)> _before = new();
    private float _jumpedAt;
    private (Num.Vector3 At, Quaternion Turn)? _exit;
    private readonly List<(Transform, Vector3)> _shrunk = new();
    private float _nextHide;
    private bool _homeKept;
    private bool _begun;
    private float _readyAt;
    private float _waitTill;
    private float _dark;
    private Texture2D _black;
    private (float Spawn, float Unspawn)? _loads;

    public Spectate(ManualLogSource log, Teleports teleports, Teleports.Locate locate, Func<Vector3, Num.Vector3> toWorld,
        Func<Num.Vector3, Vector3> toLocal, Dictionary<byte, Remote> remotes, Action<string> notice)
    {
        _log = log;
        _teleports = teleports;
        _locate = locate;
        _toWorld = toWorld;
        _toLocal = toLocal;
        _remotes = remotes;
        _notice = notice;
    }

    // set where the server's race list, not the players' own word, says who races whom
    public Func<Remote, bool> InRace = remote => remote.Racing;
    public Func<Remote, Remote> RivalOf;
    public Func<Remote, bool> OnTrack = remote => remote.Shown;
    public Func<string> SwitchHint;
    public Action Begun;
    // the racer's game said which part of the race it's in, there's something to see
    public Func<Remote, bool> Staged = _ => false;
    public Func<Remote, bool> Ending = _ => false;
    public string StopHint = "F7 TO STOP";

    // a crew battle keeps me watching from race to race, home waits till it's over
    public bool Held;

    public void KeepHome(RCC_CarControllerV3 car)
    {
        if (_homeKept || car == null)
            return;
        _homeKept = true;
        _home = _toWorld(car.transform.position);
        _homeTurn = car.transform.rotation;
    }

    public void Retarget(Remote target)
    {
        if (_step != Step.Watching || target == _target)
            return;
        _target = target;
        _overAt = 0;
        _lostAt = 0;
        _log.LogInfo($"Now watching {target.Tag}");
    }

    public bool Active => _step != Step.Off;

    public bool Hidden => _car != null;

    public bool Riding => _step == Step.Watching;

    public bool Passenger => _passenger;

    // the race's intro waits for the road and the cars, black till then
    public bool Holding;

    public bool CarsReady => _target != null && OnTrack(_target) && (Rival() is not { } rival || OnTrack(rival));

    public Remote Target => _target;

    public string Banner => _step switch
    {
        Step.Going when _passenger => $"GETTING IN WITH {_target.Tag}",
        Step.Watching when _passenger => $"RIDING WITH {_target.Tag}",
        Step.Going => $"GOING TO {_target.Tag}'S RACE",
        Step.Watching when Holding => $"LOADING THE RACE  ·  {StopHint}",
        Step.Watching when !_begun => $"WAITING FOR {_target.Tag}{(Rival() is { } other ? $" AND {other.Tag}" : "")} TO LOAD IN  ·  {StopHint}",
        Step.Watching => $"WATCHING {_target.Tag}{(Rival() is { } rival ? $" VS {rival.Tag}{SwitchHint?.Invoke()}" : "")}  ·  {StopHint}",
        Step.Returning => "GOING BACK",
        _ => null,
    };

    // the racer and whoever they race get drawn no matter how far or which scene
    public bool Watches(Remote remote) =>
        _step is Step.Going or Step.Watching && (remote == _target || remote == Rival());

    private static bool HasCar(Remote remote) => remote.Body != null && remote.Body.activeSelf;

    // the other racer's seat
    public bool Switch()
    {
        if (_step != Step.Watching || Rival() is not { } rival)
            return false;
        // their car is gone while their game loads it again, i'd be left looking at my own
        if (!HasCar(rival) && !Ending(_target))
        {
            _log.LogInfo($"Not switching to {rival.Tag}, their car isn't there");
            _notice($"{rival.Tag}'s car is still loading");
            return false;
        }
        _target = rival;
        _overAt = 0;
        _lostAt = 0;
        _log.LogInfo($"Now watching {rival.Tag}");
        return true;
    }

    public bool Start(Remote target, RCC_CarControllerV3 car)
    {
        if (Active)
            return false;
        var god = GodConstant.Instance;
        if (car == null || god == null || god.scene_currentType != GodConstant.Scene_currentType.FREEROAM)
        {
            _notice("Drive out onto the road first, then watch the race");
            return false;
        }
        if (!_locate(target, out _, out _))
        {
            var other = RivalOf?.Invoke(target);
            if (other == null || !_locate(other, out _, out _))
            {
                if (!Held)
                    _notice("Can't find that race, neither racer has a car out near you");
                return false;
            }
            target = other;
        }
        _passenger = false;
        _target = target;
        _lostAt = 0;
        if (!Held)
            _homeKept = false;
        KeepHome(car);
        _settleAt = 0;
        _overAt = 0;
        _begun = false;
        _readyAt = 0;
        _step = Step.Going;
        _teleports.Go(_teleports.ToPlayer(target, _locate, false, false));
        _log.LogInfo($"Going to watch {target.Tag}");
        return true;
    }

    public bool StartRide(Remote driver, RCC_CarControllerV3 car)
    {
        if (Active || car == null || driver.Body == null)
            return false;
        _passenger = true;
        _trail.Clear();
        _before.Clear();
        _exit = null;
        _target = driver;
        _homeKept = false;
        KeepHome(car);
        _lostAt = 0;
        _settleAt = 0;
        _overAt = 0;
        _begun = true;
        _step = Step.Going;
        if (Vector3.Distance(car.transform.position, driver.Body.transform.position) < NearMetres)
        {
            Hide(car);
            _step = Step.Watching;
        }
        else
            _teleports.Go(_teleports.ToPlayer(driver, _locate, false, false));
        _log.LogInfo($"Riding with {driver.Tag}");
        return true;
    }

    public void Stop(string why)
    {
        if (_step is Step.Off or Step.Returning)
            return;
        var watched = _car != null;
        _log.LogInfo($"Stopped watching {_target.Tag}: {why}");
        if (why != null)
            _notice(why);
        var parked = _passenger && watched && _car != null && Park(_target.Racing);
        _target = null;
        if (!watched)
        {
            _step = Step.Off;
            return;
        }
        if (_passenger && Vector3.Distance(_car.transform.position, _toLocal(_home)) < NearMetres)
        {
            var car = _car;
            car.transform.SetPositionAndRotation(_toLocal(_home), _homeTurn);
            Show();
            if (parked)
                RaceCarPhysics.SnapOntoSurface(car);
            _step = Step.Off;
            return;
        }
        // still hidden and frozen till it's back, a solid car turning up inside the racer's would shove them
        _step = Step.Returning;
        _settleAt = Time.unscaledTime + ReturnSeconds;
        _teleports.Go(new Teleports.Place
        {
            Name = "where you were",
            Kind = "PLACE",
            Pose = (out Vector3 position, out Quaternion rotation) =>
            {
                position = _toLocal(_home);
                rotation = _homeTurn;
                return true;
            },
        });
    }

    // where the driver's car was when the ride ended, once
    public bool TakeExit(RCC_CarControllerV3 car, out Vector3 at, out Quaternion turn)
    {
        var exit = _exit;
        _exit = null;
        at = exit != null ? _toLocal(exit.Value.At) : default;
        turn = exit?.Turn ?? Quaternion.identity;
        return exit != null && car != null && Vector3.Distance(car.transform.position, at) < NearMetres + ParkGap;
    }

    // my car waits where i left it when that's close, otherwise on the road the driver just came over
    private bool Park(bool racing)
    {
        // a race start moves the driver away before i hear about the race
        var back = racing && _before.Count > 0 && Time.unscaledTime - _jumpedAt < JumpSeconds;
        var trail = back ? _before : _trail;
        var door = back ? trail[^1] : (At: _toWorld(_car.transform.position), Turn: _car.transform.rotation);
        _exit = door;
        if (Num.Vector3.Distance(door.At, _home) < NearMetres)
            return false;
        for (var i = trail.Count - 1; i >= 0; i--)
        {
            var away = Num.Vector3.Distance(trail[i].At, door.At);
            if (away >= NearMetres)
                break;
            if (away < ParkGap || Entrance(_toLocal(trail[i].At)) || !Clear(_toLocal(trail[i].At), trail[i].Turn))
                continue;
            (_home, _homeTurn) = trail[i];
            return true;
        }
        var behind = _toLocal(door.At) - door.Turn * Vector3.forward * ParkGap;
        if (!back && !Entrance(behind) && Clear(behind, door.Turn) && Physics.Raycast(behind + Vector3.up * 2f, Vector3.down, out var ground, 5f, ~0, QueryTriggerInteraction.Ignore))
        {
            _home = _toWorld(ground.point + Vector3.up * 0.3f);
            _homeTurn = door.Turn;
            return true;
        }
        _exit = null;
        return false;
    }

    private static bool Entrance(Vector3 at)
    {
#if GAME_ONLINE
        return FreeWalk.AtEntrance(at);
#else
        return false;
#endif
    }

    private bool Clear(Vector3 at, Quaternion turn)
    {
        foreach (var remote in _remotes.Values)
            if (HasCar(remote) && Vector3.Distance(remote.Body.transform.position, at) < ClearMetres)
                return false;
        foreach (var collider in Physics.OverlapBox(at + Vector3.up, new Vector3(1.1f, 0.5f, 2.5f), turn, ~0, QueryTriggerInteraction.Ignore))
            if (collider.attachedRigidbody != null)
                return false;
        return true;
    }

    private void Trail()
    {
        var at = _toWorld(_car.transform.position);
        if (_trail.Count > 0)
        {
            var moved = Num.Vector3.Distance(_trail[^1].At, at);
            if (moved < 1f)
                return;
            if (moved > JumpMetres)
            {
                _before.Clear();
                _before.AddRange(_trail);
                _trail.Clear();
                _jumpedAt = Time.unscaledTime;
            }
        }
        _trail.Add((at, _car.transform.rotation));
        if (_trail.Count > TrailPoints)
            _trail.RemoveAt(0);
    }

    // after the remotes got their pose for this frame
    public void Follow(RCC_CarControllerV3 car)
    {
        if (_step == Step.Off)
            return;
        try
        {
            Run(car);
        }
        catch (Exception e)
        {
            _log.LogError($"Watching failed: {e}");
            Show();
            _target = null;
            _step = Step.Off;
        }
    }

    private void Run(RCC_CarControllerV3 car)
    {
        var now = Time.unscaledTime;
        if (_step == Step.Returning)
        {
            var home = car != null && car == _car && Vector3.Distance(car.transform.position, _toLocal(_home)) < HomeMetres;
            if (!home && now < _settleAt)
                return;
            Show();
            _step = Step.Off;
            return;
        }
        if (!_remotes.TryGetValue(_target.Id, out var still) || still != _target)
        {
            if (Held && _step == Step.Watching)
            {
                Freeze();
                return;
            }
            Stop($"{_target.Tag} left");
            return;
        }
        if (_step == Step.Going)
        {
            if (_teleports.Busy || car == null)
                return;
            if (_settleAt == 0)
            {
                _settleAt = now + SettleSeconds;
                Hide(car);
            }
            if (now < _settleAt && car == _car)
            {
                if (now >= _nextHide)
                    HideMore();
                Freeze();
                return;
            }
            _waitTill = now + WaitSeconds;
            _step = Step.Watching;
        }
        if (car == null || car != _car || GodConstant.Instance?.scene_currentType != GodConstant.Scene_currentType.FREEROAM)
        {
            Stop(_passenger ? "The ride is over" : "Stopped watching");
            return;
        }
        if (Held || _passenger || InRace(_target) || Ending(_target))
            _overAt = 0;
        else if (_overAt == 0)
            _overAt = now + OverSeconds;
        else if (now >= _overAt)
        {
            Stop("The race is over");
            return;
        }
        if (!_begun)
            Wait(now);
        if (now >= _nextHide)
            HideMore();
        // the game takes kinematic off again by itself, then my frozen car falls in place and the gauges run away
        Freeze();
        var on = Ride();
        if (on && _passenger)
            Trail();
        if (!on && _target.Shown && _target.LocalPosition is Vector3 position)
            car.transform.position = position;
        else if (on || Ending(_target))
            _lostAt = 0;
        else if (_lostAt == 0)
            _lostAt = now + (_passenger ? RideLostSeconds : LostSeconds);
        else if (now >= _lostAt)
        {
            if (Rival() is { } rival && HasCar(rival))
                Switch();
            else if (!Held)
                Stop(_passenger ? $"Lost sight of {_target.Tag}'s car" : "Lost sight of the race");
            return;
        }
        if (on || _target != null && _target.Shown)
            _lostAt = 0;
    }

    private void Wait(float now)
    {
        if (!CarsReady)
            _readyAt = 0;
        else if (_readyAt == 0)
            _readyAt = now + ReadySeconds;
        if ((_readyAt == 0 || now < _readyAt) && now < _waitTill && !Staged(_target))
            return;
        _begun = true;
        Begun?.Invoke();
        _log.LogInfo(_readyAt == 0 ? $"{_target.Tag} still isn't on the track, showing it anyway" : $"{_target.Tag} is on the track");
    }

    public void Draw(bool open, bool covered)
    {
        if (Event.current.type != EventType.Repaint)
            return;
        var dark = open && (_step == Step.Watching && Holding || covered && (_step == Step.Going || _step == Step.Watching && !_begun));
        _dark = Mathf.MoveTowards(_dark, dark ? 1f : 0f, Time.unscaledDeltaTime / FadeSeconds);
        if (_dark <= 0f)
            return;
        if (_black == null)
        {
            _black = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            _black.SetPixel(0, 0, Color.black);
            _black.Apply();
        }
        var color = GUI.color;
        GUI.color = new Color(1f, 1f, 1f, _dark);
        Hud.Texture(new Rect(0, 0, Screen.width, Screen.height), _black);
        GUI.color = color;
    }

    // also right after the game moved the racer's car, so its camera never sees mine a frame behind
    public bool Ride()
    {
        if (_step != Step.Watching || _car == null || _target?.Body == null || !_target.Body.activeSelf)
            return false;
        var on = _target.Body.transform;
        _car.transform.SetPositionAndRotation(on.position, on.rotation);
        return true;
    }

    private void Freeze()
    {
        if (_body == null || _body.isKinematic)
            return;
        _body.isKinematic = true;
        _body.velocity = Vector3.zero;
        _body.angularVelocity = Vector3.zero;
    }

    public Remote Rival() => _target == null || _passenger ? null : RivalOf != null ? RivalOf(_target) : _remotes.TryGetValue(_target.RaceRival, out var rival) ? rival : null;

    private void Hide(RCC_CarControllerV3 car)
    {
        _car = car;
        _body = car.GetComponent<Rigidbody>();
        if (_body != null)
        {
            _wasKinematic = _body.isKinematic;
            _body.isKinematic = true;
            _wasSmoothed = _body.interpolation;
            _body.interpolation = RigidbodyInterpolation.None;
        }
        foreach (var collider in car.GetComponentsInChildren<Collider>(true))
        {
            if (!collider.enabled)
                continue;
            collider.enabled = false;
            _ghosted.Add(collider);
        }
        HideMore();
        LoadFar();
    }

    // the game unloads a car some 400 m from mine, which the racer i'm not riding with easily is
    private void LoadFar()
    {
        if (_loads != null)
            return;
        _loads = (NetCars.spawnRadiusSet_, NetCars.unspawnDistanceSet_);
        NetCars.spawnRadiusSet_ = LoadMetres;
        NetCars.unspawnDistanceSet_ = LoadMetres;
        _log.LogInfo($"Watch: both racers' cars stay loaded, the game's own distances were {_loads.Value.Spawn:0} and {_loads.Value.Unspawn:0}");
    }

    // lights and flames switch their own renderers on while i'm parked on someone
    private void HideMore()
    {
        _nextHide = Time.unscaledTime + HideSeconds;
        HideGauges();
        foreach (var renderer in _car.GetComponentsInChildren<Renderer>(false))
        {
            if (!renderer.enabled)
                continue;
            renderer.enabled = false;
            _hidden.Add(renderer);
        }
        // the neon and the shadow under the car are drawn per camera, without a renderer
        Unlight<CarLight>();
        Unlight<PlanetJem.CarLights.CarUnderglow>();
        Unlight<PlanetJem.CarShadow.CarBlobShadow>();
        Unlight<Light>();
    }

    private void Unlight<T>() where T : Behaviour
    {
        foreach (var lit in _car.GetComponentsInChildren<T>(true))
        {
            if (!lit.enabled)
                continue;
            lit.enabled = false;
            _unlit.Add(lit);
        }
    }

    // my own gauges and handbrake light would read as the racer's. scaled away, the game switches them on and off itself
    private void HideGauges()
    {
        var ui = GodConstant.Instance?.UI_Data;
        if (ui == null)
            return;
        if (ui.ui_displayGauges != null)
            foreach (var gauge in ui.ui_displayGauges)
                if (gauge != null)
                    Shrink(gauge.transform);
        if (ui.ui_handbrake != null)
            Shrink(ui.ui_handbrake.transform);
        // the minimap with my speed and brake temperature
        if (ui.gpsOverview_CA != null)
            Shrink(ui.gpsOverview_CA.transform);
    }

    private void Shrink(Transform shown)
    {
        if (shown.localScale == Vector3.zero)
            return;
        _shrunk.Add((shown, shown.localScale));
        shown.localScale = Vector3.zero;
    }

    private void Show()
    {
        if (_loads is { } loads)
        {
            NetCars.spawnRadiusSet_ = loads.Spawn;
            NetCars.unspawnDistanceSet_ = loads.Unspawn;
            _loads = null;
        }
        foreach (var (shown, scale) in _shrunk)
            if (shown != null)
                shown.localScale = scale;
        _shrunk.Clear();
        foreach (var renderer in _hidden)
            if (renderer != null)
                renderer.enabled = true;
        foreach (var collider in _ghosted)
            if (collider != null)
                collider.enabled = true;
        for (var i = _unlit.Count - 1; i >= 0; i--)
            if (_unlit[i] != null)
                _unlit[i].enabled = true;
        _hidden.Clear();
        _ghosted.Clear();
        _unlit.Clear();
        if (_body != null)
        {
            _body.interpolation = _wasSmoothed;
            _body.isKinematic = _wasKinematic;
            if (!_wasKinematic)
            {
                _body.velocity = Vector3.zero;
                _body.angularVelocity = Vector3.zero;
            }
        }
        _body = null;
        _car = null;
    }
}
