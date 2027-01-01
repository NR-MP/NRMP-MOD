#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using PlanetJem.Core.FloatingOrigin;
using PlanetJem.Roads.Locations;
using PlanetJem.Roads.Navigation;
using PlanetJem.UI.PauseMap;
using UnityEngine;
using UnityEngine.UI;

namespace NightRunnersMP;

// the game's own minimap and pause map with a custom map's road on them. idea and road data by De_Gale
internal static class MapGps
{
    private static ManualLogSource _log;
    private static Dictionary<string, RoadPictures> _roads;
    private static CustomMap _map;
    private static Task<(RoadPictures.Picture Mini, RoadPictures.Picture Pause)> _drawing;
    private static drivingScene _scene;
    private static MinimapMapData _mini;
    private static MinimapMapData _gameMini;
    private static PauseMapDefinition _pause;
    private static PauseMapDefinition _gamePause;
    private static bool _roadShown;
    private static MinimapPoiDisplay _signs;
    private static Camera _lcd;
    private static Color _lcdColor;
    private static GameObject _root;
    private static readonly Dictionary<IntPtr, Teleports.Place> _spots = new();
    private static Teleports.Place _picked;

    private static bool On => _pause != null && _scene != null;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        var me = typeof(MapGps);
        var screen = typeof(PauseMapScreen);
        harmony.Patch(AccessTools.Method(typeof(PauseMapView), "BuildLabels"), new HarmonyMethod(me, nameof(BuildLabels)));
        harmony.Patch(AccessTools.Method(screen, "RefreshSelection"), postfix: new HarmonyMethod(me, nameof(RefreshSelection)));
        harmony.Patch(AccessTools.Method(screen, "OpenFastTravelWarn"), new HarmonyMethod(me, nameof(OpenFastTravelWarn)));
        harmony.Patch(AccessTools.Method(screen, "HandleRouteInput"), new HarmonyMethod(me, nameof(HandleRouteInput)));
        harmony.Patch(AccessTools.Method(screen, "CanEditRoute"), postfix: new HarmonyMethod(me, nameof(CanEditRoute)));
        harmony.Patch(AccessTools.Method(screen, nameof(PauseMapScreen.Exit)), postfix: new HarmonyMethod(me, nameof(Exit)));
        harmony.Patch(AccessTools.Method(typeof(PauseMapInfo), nameof(PauseMapInfo.Title)), new HarmonyMethod(me, nameof(Title)));
        harmony.Patch(AccessTools.Method(typeof(PauseMapInfo), nameof(PauseMapInfo.BuildScreenRows)), new HarmonyMethod(me, nameof(BuildScreenRows)));
    }

    public static void Update()
    {
        try
        {
            if (_picked != null)
            {
                var place = _picked;
                _picked = null;
                MapScreen.GoFromMap(place);
            }
            var map = MapScreen.Hooks?.Maps.Current;
            if (map != _map)
            {
                Drop();
                _map = map;
                Start();
            }
            if (_map == null)
                return;
            if (_drawing is { IsCompleted: true })
                Take();
            if (_mini != null)
                Show();
        }
        catch (Exception e)
        {
            _log.LogError($"Map GPS: {e}");
            _drawing = null;
        }
    }

    private static void Start()
    {
        if (_map == null)
            return;
        if (_roads == null)
        {
            using var packed = typeof(MapGps).Assembly.GetManifestResourceStream("roads.bin");
            _roads = RoadPictures.Load(packed);
        }
        if (_roads.TryGetValue(_map.Id, out var road))
            _drawing = Task.Run(() => (road.Minimap(), road.PauseMap()));
    }

    private static void Take()
    {
        var done = _drawing;
        _drawing = null;
        var scene = GodConstant.Instance?.floatingPoint_drivingScene;
        if (scene == null || scene.minimapMap == null || scene.pauseMapDefinition == null)
        {
            _drawing = done;
            return;
        }
        var (mini, pause) = done.Result;
        var shift = _map.Shift;
        var minimap = Keep(UnityEngine.Object.Instantiate(scene.minimapMap));
        minimap.texture_ = Texture(mini);
        minimap.worldMin_ = new Vector2(mini.MinX + shift.x, mini.MinZ + shift.z);
        minimap.worldSize_ = new Vector2(mini.SizeX, mini.SizeZ);
        var definition = Keep(UnityEngine.Object.Instantiate(scene.pauseMapDefinition));
        definition.mapTexture_ = Texture(pause);
        definition.worldToUvRowU_ = new Vector3(1f / pause.SizeX, 0f, -(shift.x + pause.MinX) / pause.SizeX);
        definition.worldToUvRowV_ = new Vector3(0f, 1f / pause.SizeZ, -(shift.z + pause.MinZ) / pause.SizeZ);
        definition.panBoundsUv_ = new Rect(0f, 0f, 1f, 1f);
        definition.regionLabels_ = new Il2CppStructArray<PauseMapRegionLabel>(0L);
        // the screen is about 1.9 times as wide as it's high
        var whole = Math.Max(pause.SizeX, pause.SizeZ * 1.9f) * 1.02f;
        var zooms = new[] { 500f, 1000f, 2000f, 4000f }.Where(z => z < whole * 0.8f).Append(whole).ToArray();
        definition.zoomLevelsMeters_ = new Il2CppStructArray<float>(zooms);
        definition.defaultZoomIndex_ = Math.Min(2, zooms.Length - 1);
        _mini = minimap;
        _pause = definition;
        _log.LogInfo($"Map GPS: {_map.Name} ready, {pause.Width}x{pause.Height}");
    }

    private static T Keep<T>(T copy) where T : UnityEngine.Object
    {
        copy.name = "NRMP map";
        copy.hideFlags = HideFlags.DontUnloadUnusedAsset;
        return copy;
    }

    private static Texture2D Texture(RoadPictures.Picture picture)
    {
        var texture = Keep(new Texture2D(picture.Width, picture.Height, TextureFormat.RGBA32, picture.Mips, false));
        texture.wrapMode = TextureWrapMode.Clamp;
        texture.filterMode = FilterMode.Trilinear;
        var pin = GCHandle.Alloc(picture.Pixels, GCHandleType.Pinned);
        try
        {
            texture.LoadRawTextureData(pin.AddrOfPinnedObject(), picture.Pixels.Length);
        }
        finally
        {
            pin.Free();
        }
        texture.Apply(false, true);
        return texture;
    }

    // the garage makes a new driving scene, so this looks every frame
    private static void Show()
    {
        var scene = GodConstant.Instance?.floatingPoint_drivingScene;
        if (scene == null || scene.minimapMap == null || scene.pauseMapDefinition == null)
            return;
        if (_scene == null || _scene.Pointer != scene.Pointer)
        {
            _scene = scene;
            _gameMini = scene.minimapMap;
            _gamePause = scene.pauseMapDefinition;
            // nothing in the game points at these while ours are in, unity unloads them then
            _gameMini.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            _gamePause.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            scene.minimapMap = _mini;
            scene.pauseMapDefinition = _pause;
            var road = scene.miniMap_gpsRoad;
            _roadShown = road == null || road.activeSelf;
            _signs = UnityEngine.Object.FindFirstObjectByType<MinimapPoiDisplay>(FindObjectsInactive.Include);
            Signs(false);
            if (GpsGuidance.Target != null)
                GpsGuidance.ClearRoute();
        }
        if (scene.miniMap_gpsRoad is { } shown && shown != null && !shown.activeSelf)
            shown.SetActive(true);
    }

    private static void Signs(bool on)
    {
        if (_signs == null)
            return;
        _signs.enabled = on;
        if (_signs.root_ != null)
            _signs.root_.gameObject.SetActive(on);
    }

    private static void Drop()
    {
        _drawing = null;
        _picked = null;
        if (_scene != null)
        {
            _scene.minimapMap = _gameMini;
            _scene.pauseMapDefinition = _gamePause;
            if (_scene.miniMap_gpsRoad != null)
                _scene.miniMap_gpsRoad.SetActive(_roadShown);
        }
        Signs(true);
        _signs = null;
        _scene = null;
        _gameMini = null;
        _gamePause = null;
        if (_mini != null)
        {
            UnityEngine.Object.Destroy(_mini.texture_);
            UnityEngine.Object.Destroy(_mini);
        }
        if (_pause != null)
        {
            UnityEngine.Object.Destroy(_pause.mapTexture_);
            UnityEngine.Object.Destroy(_pause);
        }
        _mini = null;
        _pause = null;
        ClearSpots();
    }

    private static void ClearSpots()
    {
        _spots.Clear();
        if (_root != null)
            UnityEngine.Object.Destroy(_root);
        _root = null;
    }

    // haruna's icons are in by now and nothing is placed yet
    private static bool BuildLabels(PauseMapView __instance)
    {
        if (!On || __instance.definition_ == null || __instance.definition_.Pointer != _pause.Pointer)
            return true;
        try
        {
            __instance.ClearContent();
            ClearSpots();
            // inactive so the game's Awake never runs on these
            _root = new GameObject("NRMP map spots");
            _root.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(_root);
            foreach (var place in MapScreen.MapPlaces())
                AddSpot(__instance, place);
            var camera = __instance.lcd_.camera_;
            if (_lcd == null)
                _lcdColor = camera.backgroundColor;
            _lcd = camera;
            camera.backgroundColor = new Color32(RoadPictures.Ground[0], RoadPictures.Ground[1], RoadPictures.Ground[2], 255);
        }
        catch (Exception e)
        {
            _log.LogError($"Map GPS: {e}");
        }
        return false;
    }

    private static void AddSpot(PauseMapView view, Teleports.Place place)
    {
        if (place.Pose == null || !place.Pose(out var position, out _))
            return;
        var isEnd = string.Equals(place.Name, "End", StringComparison.OrdinalIgnoreCase);
        var type = isEnd ? mapIcon.MapIconType.DESTINATION_POINT : mapIcon.MapIconType.FAST_TRAVEL;
        if (!view.style_.TryGetIcon(type, out var sprite, out var scale) && !view.style_.TryGetIcon(mapIcon.MapIconType.FAST_TRAVEL, out sprite, out scale))
            return;
        var spot = new GameObject(place.Name);
        spot.transform.SetParent(_root.transform, false);
        spot.transform.position = position;
        var icon = spot.AddComponent<mapIcon>();
        icon.canFastTravel = true;
        icon.fastTravel_location = spot.transform;
        icon.navGPS_locations = new Il2CppReferenceArray<Transform>(0L);
        icon.mapIconType = type;
        icon.mapIcon_name = place.Name;
        var poi = spot.AddComponent<RoadPointOfInterest>();
        poi.id_ = RoadPoiId.None;
        poi.displayName_ = place.Name;
        poi.mapIcon_ = icon;
        poi.visualTarget_ = spot.transform;
        poi.approachAnchors_ = new Il2CppReferenceArray<PlanetJem.Roads.RoadLocationAnchor>(0L);
        poi.fastTravelPoint_ = spot.transform;
        var template = view.iconTemplate_;
        var image = UnityEngine.Object.Instantiate(template.gameObject, template.transform.parent, false).GetComponent<Image>();
        image.gameObject.SetActive(true);
        image.sprite = sprite;
        var outline = image.gameObject.AddComponent<Outline>();
        var origin = FloatingOriginManager.Instance != null ? FloatingOriginManager.Instance.AccumulatedOriginOffset : Vector3.zero;
        view.markers_.Add(new PauseMapMarker(poi, _pause.WorldToUv(position + origin), image, outline, scale, null, 0f, default));
        _spots[poi.Pointer] = place;
    }

    private static Teleports.Place SpotOf(PauseMapMarker marker) =>
        On && marker?.Poi is { } poi && _spots.TryGetValue(poi.Pointer, out var place) ? place : null;

    private static void RefreshSelection(PauseMapScreen __instance)
    {
        if (SpotOf(__instance.navigator_?.selected_) == null)
            return;
        __instance.selectedFastTravel_ = true;
        __instance.selectedGarage_ = null;
    }

    // teleporting is free here, so no price question. the menu closes a frame later, the game is still busy with this one
    private static bool OpenFastTravelWarn(PauseMapScreen __instance)
    {
        if (!On)
            return true;
        _picked = SpotOf(__instance.navigator_?.selected_);
        return false;
    }

    private static bool HandleRouteInput() => !On;

    private static void CanEditRoute(ref bool __result)
    {
        if (On)
            __result = false;
    }

    private static void Exit()
    {
        if (_lcd != null)
            _lcd.backgroundColor = _lcdColor;
        _lcd = null;
    }

    private static bool Title(PauseMapMarker marker, ref string __result)
    {
        if (SpotOf(marker) is not { } place)
            return true;
        __result = place.Name.ToUpperInvariant();
        return false;
    }

    private static bool BuildScreenRows(PauseMapMarker marker) => SpotOf(marker) == null;
}
#endif
