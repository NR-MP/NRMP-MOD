#if GAME_ONLINE
using BepInEx.Logging;
using HarmonyLib;
using PlanetJem.Multiplayer;
using PlanetJem.PhotoMode;
using PlanetJem.Walk;
using UnityEngine;

namespace NightRunnersMP;

// photo mode freezes every car and the traffic, the game's own pause menu doesn't do that in a session
internal static class PhotoLive
{
    private static ManualLogSource _log;
    private static RCC_CarControllerV3 _car;
    private static Vector3 _velocity;
    private static Vector3 _spin;
    private static bool _movingOthers;

    public static bool Open => GameHooks.Net is { Running: true } && PhotomodeController.IsActive;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        var self = typeof(PhotoLive);
        harmony.Patch(AccessTools.Method(typeof(PhotomodeController), "ShouldFreezeWorldForCurrentMode"), postfix: new HarmonyMethod(self, nameof(Freeze)));
        harmony.Patch(AccessTools.Method(typeof(PhotomodeController), "AcquireWorldState"), postfix: new HarmonyMethod(self, nameof(Hold)));
        // the replay puts back the held state in here, so let go after it
        harmony.Patch(AccessTools.Method(typeof(PhotomodeController), "CompleteExit"), postfix: new HarmonyMethod(self, nameof(Release)));
        harmony.Patch(AccessTools.Method(typeof(NetCars), nameof(NetCars.Tick)), new HarmonyMethod(self, nameof(MoveOthers)), finalizer: new HarmonyMethod(self, nameof(MovedOthers)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(PhotomodeController), nameof(PhotomodeController.IsActive)), postfix: new HarmonyMethod(self, nameof(Active)));
    }

    private static void Freeze(ref bool __result)
    {
        if (GameHooks.Net is { Running: true })
            __result = false;
    }

    // NetCar skips Prepare and Update while photo mode is open
    private static void MoveOthers() => _movingOthers = true;

    private static void MovedOthers() => _movingOthers = false;

    private static void Active(ref bool __result)
    {
        if (_movingOthers)
            __result = false;
    }

    // the others get one held state of my car while I'm in here, so it stays where they see it
    private static void Hold()
    {
        Release();
        if (GameHooks.Net is not { Running: true } || WalkBody.Current is { IsWalking: true })
            return;
        var car = GodConstant.Instance?.playerCar;
        var body = car?.rigid;
        if (body == null || body.isKinematic)
            return;
        _car = car;
        _velocity = body.linearVelocity;
        _spin = body.angularVelocity;
        body.isKinematic = true;
        _log.LogInfo($"Photo mode: world stays live, own car held at {_velocity.magnitude * 3.6f:0} km/h");
    }

    private static void Release()
    {
        var car = _car;
        _car = null;
        if (car == null || car.rigid == null)
            return;
        car.rigid.isKinematic = false;
        car.rigid.linearVelocity = _velocity;
        car.rigid.angularVelocity = _spin;
        car.rigid.WakeUp();
    }
}
#endif
