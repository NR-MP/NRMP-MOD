#if GAME_ONLINE
using System;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using PlanetJem.Input;
using PlanetJem.UI.Hints;
using PlanetJem.UI.PauseMap;
using UnityEngine;

namespace NightRunnersMP;

// the pause map's own garage fast travel, free on a server and with the car storage added
internal static class MapGarages
{
    private static ManualLogSource _log;
    private static bool _free;
    private static changeScene _storage;

    private static bool Online => MapScreen.Hooks != null && OnlineScreen.Hooks?.IsWelcomed() == true;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        var me = typeof(MapGarages);
        var screen = typeof(PauseMapScreen);
        harmony.Patch(AccessTools.Method(screen, "RefreshSelection"), postfix: new HarmonyMethod(me, nameof(RefreshSelection)));
        harmony.Patch(AccessTools.Method(screen, "OpenFastTravelWarn"), new HarmonyMethod(me, nameof(OpenFastTravelWarn)));
        harmony.Patch(AccessTools.Method(typeof(GodConstant), nameof(GodConstant.jumpToGarage_start)), new HarmonyMethod(me, nameof(JumpToGarage)));
    }

    private static void RefreshSelection(PauseMapScreen __instance)
    {
        if (__instance.sendCarMode_ || !Online || GarageOf(__instance.navigator_?.selected_) is not { } garage)
            return;
        __instance.selectedFastTravel_ = true;
        __instance.selectedGarage_ = garage;
    }

    private static bool OpenFastTravelWarn(PauseMapScreen __instance)
    {
        _free = false;
        var marker = __instance.navigator_?.selected_;
        if (!Online || __instance.selectedGarage_ == null || marker == null)
            return true;
        try
        {
            var reason = !Owned(__instance.selectedGarage_.homegarageSpotID) ? "You don't own this garage"
                : MapScreen.Hooks.Maps.Current != null ? "Go back to Haruna first" : MapScreen.Hooks.Blocked();
            if (reason != null)
            {
                __instance.OpenNotice(reason.ToUpperInvariant(), null);
                return false;
            }
            var name = new Il2CppReferenceArray<Il2CppSystem.Object>(new Il2CppSystem.Object[] { PauseMapInfo.Title(marker).ToUpper() });
            __instance.warn_ = UIHints.OpenWarn(PlanetJem.Localization.Locale.warn_teleport_to_player.Format(name), UIWarnStyle.Noise, OnlineScreen.Pack(
                OnlineScreen.Hint("Teleport", InputActionId.NavConfirm, () =>
                {
                    _free = true;
                    __instance.OnFastTravelConfirm();
                }),
                OnlineScreen.Hint("Cancel", InputActionId.NavCancel, __instance.CloseWarn)));
            return false;
        }
        catch (Exception e)
        {
            _log.LogError($"Garage teleport: {e}");
            return true;
        }
    }

    private static bool Owned(homegarageSpot.HouseSaveID house)
    {
        if (house == homegarageSpot.HouseSaveID._CAR_STORAGE)
            return true;
        var owned = GodConstant.Instance?.owned_homeGarages;
        if (owned != null)
            foreach (var home in owned)
                if (home == house)
                    return true;
        return false;
    }

    private static void JumpToGarage(ref int cost)
    {
        if (_free)
            cost = 0;
        _free = false;
    }

    // the game's garage list leaves the car storage out
    private static changeScene Storage()
    {
        if (_storage != null)
            return _storage;
        foreach (var entrance in UnityEngine.Resources.FindObjectsOfTypeAll<changeScene>())
            if (entrance.gameObject.scene.IsValid() && entrance.homegarageSpotID == homegarageSpot.HouseSaveID._CAR_STORAGE && entrance.jumpToGarage_spawnPoint != null)
                return _storage = entrance;
        return null;
    }

    // the game shuts the door behind the car
    public static bool WayOut(Vector3 from, out Vector3 position, out Quaternion rotation)
    {
        position = from;
        rotation = Quaternion.identity;
        var garages = GodConstant.Instance?.floatingPoint_drivingScene?.homegarageSpot_garages;
        if (garages == null)
            return false;
        foreach (var garage in garages)
        {
            var entrance = garage != null ? garage.garage_changeScene : null;
            if (entrance == null || entrance.jumpToGarage_spawnPoint == null || entrance.homegarageSpawnPoint == null || entrance.endCinematic == null)
                continue;
            // this trigger covers the room behind the door
            var room = entrance.endCinematic.GetComponent<BoxCollider>();
            if (room == null)
                continue;
            var at = room.transform.InverseTransformPoint(from) - room.center;
            var half = room.size / 2;
            if (Mathf.Abs(at.x) > half.x || Mathf.Abs(at.y) > half.y || Mathf.Abs(at.z) > half.z)
                continue;
            var spot = entrance.jumpToGarage_spawnPoint;
            position = spot.position;
            rotation = spot.rotation;
            // some of these spots face the door
            if (Vector3.Dot(spot.forward, entrance.homegarageSpawnPoint.forward) < -0.5f)
                rotation *= Quaternion.Euler(0, 180, 0);
            return true;
        }
        return false;
    }

    private static changeScene GarageOf(PauseMapMarker marker)
    {
        var icon = marker?.Poi != null ? marker.MapIcon : null;
        if (icon == null)
            return null;
        var house = icon.mapIconType == mapIcon.MapIconType.CAR_STORAGE ? homegarageSpot.HouseSaveID._CAR_STORAGE
            : icon.mapIcon_homegarage != null ? icon.mapIcon_homegarage.homegarageSpotID : homegarageSpot.HouseSaveID.null_type;
        var garages = GodConstant.Instance?.floatingPoint_drivingScene?.homegarageSpot_garages;
        if (house == homegarageSpot.HouseSaveID.null_type || garages == null)
            return null;
        if (house == homegarageSpot.HouseSaveID._CAR_STORAGE)
            return Storage();
        foreach (var garage in garages)
            if (garage != null && garage.homegarageSpotID == house && garage.garage_changeScene != null && garage.garage_changeScene.jumpToGarage_spawnPoint != null)
                return garage.garage_changeScene;
        return null;
    }
}
#endif
