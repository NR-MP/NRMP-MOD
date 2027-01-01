using System.Collections.Generic;
using BepInEx.Logging;
using PlanetJem.Multiplayer;
using PlanetJem.Roads.Traffic;
using UnityEngine;

namespace NightRunnersMP;

// logs traffic near me that stands still for long and takes my own stuck cars off the road
// the game only untangles two cars of different players, a queue behind a parked player stays forever
internal sealed class TrafficStands
{
    private const float CheckEvery = 1f;
    private const float Near = 80f;
    private const float StandingMps = 0.3f;
    private const float LongAfter = 8f;
    private const float GoneAfter = 20f;
    private const float SignalRange = 60f;

    private readonly ManualLogSource _log;
    private readonly Dictionary<uint, float> _since = new();
    private readonly HashSet<uint> _told = new();
    private readonly HashSet<uint> _seen = new();
    private readonly List<Vector3> _signals = new();
    private readonly List<NetTraffic.Car> _stuck = new();
    private float _checkAt;

    public TrafficStands(ManualLogSource log) => _log = log;

    public void Clear()
    {
        _since.Clear();
        _told.Clear();
    }

    public void Tick(NetTraffic traffic, ModSession session)
    {
        var now = Time.unscaledTime;
        if (now < _checkAt)
            return;
        _checkAt = now + CheckEvery;
        var me = GodConstant.Instance?.playerCar;
        if (me == null)
            return;
        var at = me.transform.position;
        _seen.Clear();
        _signals.Clear();
        _stuck.Clear();
        traffic.Snapshot();
        var cars = traffic.scratch_;
        for (var i = 0; i < cars.Count; i++)
        {
            var car = cars[i];
            if (car?.Vehicle == null)
                continue;
            var spot = car.Vehicle.transform.position;
            var away = Vector3.Distance(at, spot);
            var driver = car.Vehicle.driver_;
            var speed = car.Local && driver != null ? driver.SpeedMps : car.State.Speed;
            var why = car.Local && driver != null ? driver.ControlStatus : (TrafficControlStatus)car.State.Status;
            if (why == TrafficControlStatus.RedLight)
                _signals.Add(spot);
            if (speed > StandingMps)
                continue;
            _seen.Add(car.Id);
            if (!_since.TryGetValue(car.Id, out var since))
                _since[car.Id] = since = now;
            if (now - since >= GoneAfter && car.Local && !traffic.held_)
                _stuck.Add(car);
            if (now - since < LongAfter || away > Near || !_told.Add(car.Id))
                continue;
            var who = car.Local ? "me" : car.HasMover ? session.NameOf(car.Mover.Value) : "nobody";
            _log.LogInfo($"Traffic {car.Id:x} stands still for {now - since:0} s, {away:0} m from me, driven by {who}, {why}, last word {traffic.now_ - car.Arrived:0.0} s ago{(traffic.held_ ? ", my traffic is frozen" : "")}");
        }
        cars.Clear();
        foreach (var car in _stuck)
            Remove(traffic, car);
        foreach (var id in new List<uint>(_since.Keys))
        {
            if (_seen.Contains(id))
                continue;
            if (_told.Remove(id))
                _log.LogInfo($"Traffic {id:x} moves again or is gone after {now - _since[id]:0} s");
            _since.Remove(id);
        }
    }

    private void Remove(NetTraffic traffic, NetTraffic.Car car)
    {
        var spot = car.Vehicle.transform.position;
        foreach (var signal in _signals)
            if (Vector3.Distance(signal, spot) < SignalRange)
                return;
        _log.LogInfo($"Traffic {car.Id:x} taken off the road, stuck for {Time.unscaledTime - _since[car.Id]:0} s, {car.Vehicle.driver_?.ControlStatus}");
        // recycling alone hands the car to the nearest player
        traffic.SendGone(car.Id);
        traffic.gone_[car.Id] = traffic.now_;
        traffic.Drop(car);
        _since.Remove(car.Id);
        _told.Remove(car.Id);
    }
}
