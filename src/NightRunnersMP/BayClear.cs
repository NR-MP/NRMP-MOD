#if GAME_ONLINE
using System.Collections.Generic;
using BepInEx.Logging;
using PlanetJem.Environment.Props;
using PlanetJem.Multiplayer;
using PlanetJem.Roads.Traffic;
using UnityEngine;

namespace NightRunnersMP;

// the game only clears a bay it handed out itself, and not always in time. whatever else a player's car comes to rest in goes the same way
internal sealed class BayClear
{
    private const float CheckSeconds = 1f;
    private const float RestMeters = 0.3f;
    private const float PropClearMeters = 0.5f;
    private const float NoteMeters = 4f;
    private const float SideMeters = 0.4f;
    private const float CenterHeight = 0.9f;
    private const float BayMeters = 1.5f;
    private static readonly Vector3 Nowhere = new(0f, -100000f, 0f);

    private readonly ManualLogSource _log;
    private readonly Dictionary<byte, Vector3> _last = new();
    private readonly HashSet<int> _asked = new();
    private readonly HashSet<byte> _noted = new();
    private readonly List<(byte Id, RCC_CarControllerV3 Car, string Name)> _cars = new();
    private readonly Il2CppSystem.Collections.Generic.List<Rigidbody> _props = new();
    private readonly Il2CppSystem.Collections.Generic.List<car_AIRacer> _racers = new();
    private readonly Dictionary<byte, Vector3> _blocked = new();
    private readonly List<byte> _gone = new();
    private float _next;

    public int Props { get; private set; }
    public int Racers { get; private set; }

    public BayClear(ManualLogSource log) => _log = log;

    public bool Due => Time.unscaledTime >= _next;

    public List<(byte Id, RCC_CarControllerV3 Car, string Name)> Cars => _cars;

    public List<(byte Id, Vector3 At, string Name)> Parked { get; } = new();

    public void Tick(NetMeetspots spots)
    {
        _next = Time.unscaledTime + CheckSeconds;
        var god = GodConstant.Instance;
        var spot = god != null && god.scene_currentType == GodConstant.Scene_currentType.MEETSPOT ? god.currentmeetspot : null;
        if (spot == null)
        {
            _last.Clear();
            _asked.Clear();
            _noted.Clear();
            _cars.Clear();
            Road(spots);
            return;
        }
        Parked.Clear();
        _blocked.Clear();
        // the game goes back to the road bay it last drew a player on once I leave, also when they parked somewhere else since and I now land on it
        if (spots != null)
            for (var i = 0; i < spots.spotPositions_.Length; i++)
                spots.spotPositions_[i] = Nowhere;
        foreach (var (id, car, name) in _cars)
        {
            if (car == null || !car.gameObject.activeInHierarchy)
            {
                _last.Remove(id);
                continue;
            }
            var position = car.transform.position;
            var rested = _last.TryGetValue(id, out var before) && (before - position).sqrMagnitude < RestMeters * RestMeters;
            _last[id] = position;
            if (!rested)
                _noted.Remove(id);
            else
                Clear(spot, id, car, name);
        }
        _cars.Clear();
    }

    // a player in the PA is drawn on the road at the free bay nearest their place and lands on it when they leave. a prop on that bay sends each game to a different one
    private void Road(NetMeetspots spots)
    {
        _gone.Clear();
        foreach (var id in _blocked.Keys)
            _gone.Add(id);
        foreach (var (id, at, name) in Parked)
        {
            _gone.Remove(id);
            if (_blocked.TryGetValue(id, out var known) && (known - at).sqrMagnitude < RestMeters * RestMeters && PropSpawnOccupancy.IsBlocked(at))
                continue;
            _blocked[id] = at;
            PropSpawnOccupancy.BlockArea(at, BayMeters);
            var bay = spots != null && id < spots.spotPositions_.Length ? spots.spotPositions_[id] : Nowhere;
            _log.LogInfo($"PA: player {id} ({name}) is parked in the PA at {at}, props within {BayMeters} m of that place go back to their pool, the game draws the car on the bay at {bay}");
        }
        foreach (var id in _gone)
            _blocked.Remove(id);
        Parked.Clear();
    }

    private void Clear(meetSpot spot, byte id, RCC_CarControllerV3 car, string name)
    {
        _props.Clear();
        _racers.Clear();
        // the game's own look at what stands in a bay
        var found = MeetspotBayCheck.Check(car.transform.position, car.transform.rotation, car.GetComponent<Rigidbody>(), spot.parking_racers, _props, _racers);
        var wider = Wider(car);
        if (_noted.Add(id))
            _log.LogInfo($"PA: the car of player {id} ({name}) came to rest at {car.transform.position}, the game's bay check says {found} with {_props.Count - wider} props and {_racers.Count} racers, {wider} more props within {SideMeters} m of its sides, within {NoteMeters} m: {Near(car)}");
        if (_props.Count == 0 && _racers.Count == 0)
            return;
        var names = new List<string>();
        for (var i = 0; i < _props.Count; i++)
        {
            var prop = _props[i];
            if (prop == null || !prop.gameObject.activeInHierarchy)
                continue;
            // the pool takes it back. one it does not own is still there on the next look and gets switched off
            if (_asked.Add(prop.GetInstanceID()))
            {
                names.Add(prop.name);
                PropSpawnOccupancy.BlockArea(prop.position, PropClearMeters);
            }
            else
            {
                names.Add(prop.name + " (switched off)");
                prop.gameObject.SetActive(false);
            }
            Props++;
        }
        for (var i = 0; i < _racers.Count; i++)
        {
            var racer = _racers[i];
            if (racer == null || !racer.gameObject.activeSelf)
                continue;
            names.Add(racer.name);
            racer.gameObject.SetActive(false);
            Racers++;
        }
        if (names.Count > 0)
            _log.LogInfo($"PA: the car of player {id} ({name}) stands at {car.transform.position} where the game had {string.Join(", ", names)} ({found}), cleared");
    }

    // the game's box is the car itself, a parked prop from the next bay that pokes into the doors is not in it
    private int Wider(RCC_CarControllerV3 car)
    {
        var rotation = car.transform.rotation;
        var half = MeetspotBayCheck.HalfExtents + new Vector3(SideMeters, 0f, 0f);
        var added = 0;
        foreach (var collider in Physics.OverlapBox(car.transform.position + rotation * (Vector3.up * CenterHeight), half, rotation, ~0, QueryTriggerInteraction.Ignore))
        {
            var body = collider != null ? collider.attachedRigidbody : null;
            if (body == null || body.transform.IsChildOf(car.transform) || _props.Contains(body))
                continue;
            if (body.GetComponent<TrafficParkedCar>() == null && body.GetComponent<PropRigidBody>() == null)
                continue;
            _props.Add(body);
            added++;
        }
        return added;
    }

    private static string Near(RCC_CarControllerV3 car)
    {
        var at = car.transform.position;
        var seen = new Dictionary<int, (string Name, float Meters)>();
        foreach (var collider in Physics.OverlapSphere(at, NoteMeters))
        {
            var body = collider != null ? collider.attachedRigidbody : null;
            if (body == null || body.transform.IsChildOf(car.transform))
                continue;
            var meters = Vector3.Distance(collider.bounds.ClosestPoint(at), at);
            var key = body.GetInstanceID();
            if (!seen.TryGetValue(key, out var known) || meters < known.Meters)
                seen[key] = ($"{body.name} [{LayerMask.LayerToName(collider.gameObject.layer)}{(body.GetComponent<TrafficParkedCar>() != null ? ", parked car" : "")}{(body.GetComponent<PropRigidBody>() != null ? ", prop" : "")}]", meters);
        }
        var text = "";
        foreach (var (name, meters) in seen.Values)
            text += $"{(text.Length > 0 ? ", " : "")}{name} {meters:0.0} m";
        return text.Length > 0 ? text : "nothing";
    }
}
#endif
