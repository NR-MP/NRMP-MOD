#if GAME_ONLINE
using System;
using System.Collections.Generic;
using BepInEx.Logging;
using HarmonyLib;
using PlanetJem.Multiplayer;

namespace NightRunnersMP;

// the game gives a nearby car's body its driver's pedals but not its engine speed, and that car's own engine sees no load, so it idles while its driver revs
internal static class CarRevs
{
    private static readonly Dictionary<IntPtr, float> Rpm = new();
    private static ManualLogSource _log;
    private static bool _failed;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        harmony.Patch(AccessTools.Method(typeof(RCC_CarControllerV3), "Engine"), postfix: new HarmonyMethod(typeof(CarRevs), nameof(Set)));
        harmony.Patch(AccessTools.Method(typeof(RCC_CarControllerV3), "Sounds"), prefix: new HarmonyMethod(typeof(CarRevs), nameof(Set)));
    }

    public static void Tick(NetCars cars, ModSession session, byte me)
    {
        Rpm.Clear();
        foreach (var slot in session.Slots)
        {
            if (slot == me || slot >= cars.netCars_.Length)
                continue;
            var held = cars.netCars_[slot];
            var car = held?.Car;
            if (car == null || !held.HasState || !held.IsPhysics)
                continue;
            Rpm[car.Pointer] = held.shown_.Rpm;
        }
    }

    public static void Clear() => Rpm.Clear();

    private static void Set(RCC_CarControllerV3 __instance)
    {
        if (_failed || Rpm.Count == 0)
            return;
        try
        {
            if (!Rpm.TryGetValue(__instance.Pointer, out var rpm))
                return;
            __instance.engineRPM = rpm;
            __instance.engineRPM_UI = rpm;
        }
        catch (Exception e)
        {
            _failed = true;
            _log.LogWarning($"Nearby cars keep their idle sound, setting their revs failed: {e.Message}");
        }
    }
}
#endif
