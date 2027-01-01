#if RACE_TEST
using PlanetJem.Multiplayer;
using PlanetJem.Races;
using UnityEngine;

namespace NightRunnersMP;

// test builds only: the game's race AI drives my car in a player race
internal static class RaceDriver
{
    public static bool On;
    private static RaceAiController _ai;
    private static RaceHost _host;
    private static float _nextSay;

    public static string State => $"on {On}, {(_ai == null ? "not driving" : $"{_ai.State} at {_ai.Progress:F2}, finished {_ai.Finished}")}, phase {(_host == null ? "none" : _host.Phase.ToString())}";

    // the game doesn't count a car with the race AI in it as the player
    public static bool PlayerCar(ref RCC_CarControllerV3 __result)
    {
        if (_ai == null)
            return true;
        __result = _ai.Car;
        return false;
    }

    public static void Tick(RCC_CarControllerV3 car, BepInEx.Logging.ManualLogSource log, int side)
    {
        if (!On)
            return;
        var racing = NetSystem.CurrentPlayerRace != null;
        if (racing && _host == null)
            _host = Object.FindObjectOfType<RaceHost>();
        var going = racing && _host != null && _host.Phase == RacePhase.Racing;
        if (going && _ai == null && car != null)
        {
            _ai = RaceAiSpawner.Adopt(car, _host.route_, _host.startGrid_);
            _ai.SetRace(_host.checkpoints_, _host.laps_);
            _ai.StartFollowing();
            log.LogInfo($"Race driver: took the wheel, {State}");
        }
        else if (!going && _ai != null)
        {
            log.LogInfo($"Race driver: let go, {State}");
            _ai.StopFollowing();
            Object.Destroy(_ai);
            _ai = null;
            if (car != null)
            {
                car.externalController = false;
                car.raceAiControlled_ = false;
                if (car.carData != null)
                    car.carData.raceAi_playerDrivePhysics = false;
            }
        }
        // the AI steers my car but leaves it in first gear at walking pace
        if (_ai != null && !_ai.Finished && car.speed < (side == 0 ? 75f : 55f))
            car.rigid.velocity += car.transform.forward * (6f * Time.deltaTime);
        if (_ai != null && Time.unscaledTime > _nextSay)
        {
            _nextSay = Time.unscaledTime + 5f;
            log.LogInfo($"Race driver: {State}, {car.speed:F0} km/h");
        }
        if (!racing)
            _host = null;
    }
}
#endif
