using BepInEx.Configuration;
using BepInEx.Logging;
using PlanetJem.Roads.Traffic;
using UnityEngine;

namespace NightRunnersMP;

// traffic off on your screen. the game turns traffic back on itself after meetspots and loads, so this keeps checking
internal sealed class Traffic
{
    private const float CheckEvery = 1f;

    public static ConfigEntry<bool> Off;

    private readonly ManualLogSource _log;
    private float _checkAt;
    private bool _stopped;
    private bool _following;
    private bool _watching;
    private bool _spawned;

    public Traffic(ManualLogSource log) => _log = log;

    public bool Following
    {
        get => _following;
        set
        {
            if (_following == value)
                return;
            _following = value;
            _checkAt = 0f;
        }
    }

    // no traffic of my own, the racers' still shows. with traffic off the game wouldn't show theirs either
    public bool Watching
    {
        get => _watching;
        set
        {
            if (_watching == value)
                return;
            _watching = value;
            var coordinator = TrafficCoordinator.Instance;
            if (value)
                _spawned = coordinator == null || coordinator.autoSpawn_;
            if (coordinator == null)
                return;
            if (value)
            {
                coordinator.autoSpawn_ = false;
                coordinator.ClearTraffic();
            }
            else
            {
                coordinator.autoSpawn_ = _spawned;
                if (_spawned && coordinator.IsTrafficEnabled && coordinator.activeVehicles_.Count == 0)
                    Warmup(coordinator);
            }
        }
    }

    public void Clear()
    {
        if (_watching)
            TrafficCoordinator.Instance?.ClearTraffic();
    }

    public void Tick()
    {
        if (Time.unscaledTime < _checkAt)
            return;
        _checkAt = Time.unscaledTime + CheckEvery;
        var coordinator = TrafficCoordinator.Instance;
        if (coordinator == null)
            return;
        if (_watching)
            coordinator.autoSpawn_ = false;
#if GAME_ONLINE
        // agreed with the other racer, so the race has it for both. the game starts and stops it there itself
        if (GodConstant.Instance is { race_isPvp: true } && PlanetJem.Multiplayer.NetSystem.CurrentPlayerRace is { Traffic: true })
        {
            _stopped = false;
            return;
        }
#endif
        var off = Off.Value || _following;
        if (off && coordinator.IsTrafficEnabled)
        {
            coordinator.SetTrafficEnabled(false, true);
            if (!_stopped)
                _log.LogDebug(_following ? "Traffic off, showing the shared traffic" : "Traffic off");
            _stopped = true;
        }
        // only give it back if we were the ones holding it off, a meetspot keeps its own traffic off
        else if (!off && _stopped)
        {
            coordinator.SetTrafficEnabled(true, false);
            _stopped = false;
            Warmup(coordinator);
            _log.LogDebug("Traffic back on");
        }
    }

    // fills the roads at once like after a fast travel, otherwise taking over from a host starts on empty roads
    private void Warmup(TrafficCoordinator coordinator)
    {
        try
        {
            var car = coordinator.ResolvePlayerCar();
            if (car != null)
                coordinator.WarmupAroundAsync(car.transform.position, new Il2CppSystem.Threading.CancellationToken());
        }
        catch (System.Exception e)
        {
            _log.LogWarning($"Traffic warmup failed: {e.Message}");
        }
    }

    public void Toggle()
    {
        Off.Value = !Off.Value;
        _checkAt = 0f;
    }
}
