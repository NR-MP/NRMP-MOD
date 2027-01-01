using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using Cysharp.Threading.Tasks;
using PlanetJem.Core.FloatingOrigin;
using PlanetJem.Environment;
using PlanetJem.Roads;
using PlanetJem.Walk;
using UnityEngine;
#if URP
using PlanetJem.Rendering;
using PlanetJem.Weather;
using UnityEngine.Rendering;
#else
using UnityEngine.AzureSky;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;
#endif
using UnityEngine.SceneManagement;

namespace NightRunnersMP;

internal sealed class Haruna
{
    private const float UnloadTimeout = 15f;

    private readonly ManualLogSource _log;
    private readonly List<(Behaviour Part, bool Enabled)> _parts = new();
    private readonly List<Renderer> _world = new();
    private Scene _scene;
    private RoadNetwork _roads;
    private bool _roadsOn;
    private Sky _sky;
    private UniTask _unload;
    private float _unloadUntil;

    public bool Captured { get; private set; }

    public bool Suspended { get; private set; }

    public bool Streamed { get; private set; }

    public bool Unloading { get; private set; }

    public Haruna(ManualLogSource log) => _log = log;

    public void Capture()
    {
        Captured = true;
        _scene = SceneManager.GetActiveScene();
        _parts.Clear();
        _sky = new Sky();
#if URP
        // the sky, its sun and moon and the looks stay on over a map
        var sky = Resources.FindObjectsOfTypeAll<SkySystem>().FirstOrDefault(s => s != null && s.gameObject.scene.IsValid());
        var sun = sky != null ? sky.sun_ : null;
        var moon = sky != null ? sky.moon_ : null;
        foreach (var light in Resources.FindObjectsOfTypeAll<Light>())
            if (light != null && light != sun && light != moon && light.gameObject.scene == _scene && light.GetComponentInParent<RCC_CarControllerV3>() == null)
                _parts.Add((light, light.enabled));
#else
        foreach (var volume in Resources.FindObjectsOfTypeAll<PostProcessVolume>())
            if (volume != null && volume.isGlobal && volume.gameObject.scene.IsValid())
                _parts.Add((volume, volume.enabled));
        foreach (var light in Resources.FindObjectsOfTypeAll<Light>())
            if (light != null && light.gameObject.scene == _scene && light.GetComponentInParent<RCC_CarControllerV3>() == null)
                _parts.Add((light, light.enabled));
        AddSky<AzureSkyManager>();
        AddSky<AzureSkyEffects>();
        AddSky<AzureSkyFogScattering>();
        AddSky<AzureSkyWeatherZone>();
        AddSky<AzureThunderEffect>();
        AddSky<AzureCameraLookAt>();
#endif
        foreach (var terrain in Resources.FindObjectsOfTypeAll<Terrain>())
            if (terrain != null && InWorld(terrain.gameObject))
                _parts.Add((terrain, terrain.enabled));
        _roads = Resources.FindObjectsOfTypeAll<RoadNetwork>().FirstOrDefault(r => r != null && r.gameObject.scene.IsValid());
        _roadsOn = _roads != null && _roads.enabled;
        Streamed = MapChunkStreamer.Instance != null;
        _log.LogDebug($"Map travel: Haruna captured, scene {_scene.name}, {_parts.Count} lights and sky parts, roads {(_roads != null ? "found" : "not found")}, streamer {(Streamed ? "found" : "not found")}");
    }

    // what streaming leaves behind (PAs, far scenery) would show from a map, the scene itself has to stay for the game's managers
    private void CaptureWorld()
    {
        _world.Clear();
        var kept = new List<Renderer>();
        foreach (var renderer in Resources.FindObjectsOfTypeAll<MeshRenderer>())
            Sort(renderer, kept);
        foreach (var renderer in Resources.FindObjectsOfTypeAll<SkinnedMeshRenderer>())
            Sort(renderer, kept);
        _log.LogDebug($"Map travel: Haruna world to hide: {Roots(_world)}; staying: {Roots(kept)}");
    }

    private void Sort(Renderer renderer, List<Renderer> kept)
    {
        if (renderer == null || renderer.forceRenderingOff || !InWorld(renderer.gameObject))
            return;
        (Travels(renderer.transform) ? kept : _world).Add(renderer);
    }

    private static bool InWorld(GameObject go)
    {
        var scene = go.scene;
        return scene.IsValid() && scene.isLoaded && scene.name != "DontDestroyOnLoad";
    }

    private static bool Travels(Transform part)
    {
        return part.GetComponentInParent<RCC_CarControllerV3>(true) != null
            || part.GetComponentInParent<Camera>(true) != null
            || part.GetComponentInParent<LocalController>(true) != null
            || part.GetComponentInParent<RCC_Skidmarks>(true) != null
#if URP
            || part.GetComponentInParent<SkySystem>(true) != null
            || part.GetComponentInParent<WeatherSystem>(true) != null
#endif
            || part.root.name.StartsWith("NRMP");
    }

    private static string Roots(List<Renderer> renderers)
    {
        var roots = renderers.GroupBy(r => $"{r.gameObject.scene.name}/{r.transform.root.name}").OrderByDescending(g => g.Count()).ToList();
        return $"{renderers.Count} renderers under {roots.Count} roots ({string.Join(", ", roots.Take(12).Select(g => $"{g.Key} {g.Count()}"))})";
    }

    public void Suspend()
    {
        if (!Captured || Suspended)
            return;
        Suspended = true;
        if (_roads != null)
        {
            _roads.enabled = false;
            var manager = FloatingOriginManager.Instance;
            if (manager != null && manager.shiftHandlers_ != null)
                manager.shiftHandlers_ = manager.shiftHandlers_.Where(h => h != _roads).ToArray();
            manager?.CacheShiftHandlers();
        }
        if (Streamed)
        {
            MapChunkStreamer.StopStreaming();
            _unload = MapChunkStreamer.UnloadAllAsync(Il2CppSystem.Threading.CancellationToken.None);
            _unloadUntil = Time.unscaledTime + UnloadTimeout;
            Unloading = true;
        }
        else
        {
            CaptureWorld();
        }
        _log.LogDebug($"Map travel: Haruna road network {(_roads != null ? "off and out of the shift handlers" : "not found")}, chunk streaming {(Streamed ? "stopped, unloading chunks" : "not found")}");
    }

    public void Tick()
    {
        if (!Unloading)
            return;
        var timedOut = Time.unscaledTime >= _unloadUntil;
        if (_unload.Status == UniTaskStatus.Pending && !timedOut)
            return;
        Unloading = false;
        CaptureWorld();
        _log.LogDebug(timedOut ? "Map travel: Haruna chunks took too long to unload, going anyway" : "Map travel: Haruna chunks unloaded");
    }

#if !URP
    private void AddSky<T>() where T : Behaviour
    {
        foreach (var part in Resources.FindObjectsOfTypeAll<T>())
            if (part != null && part.gameObject.scene.IsValid())
                _parts.Add((part, part.enabled));
    }
#endif

    public void Activate(Scene map)
    {
        var active = map.IsValid() && map.isLoaded && SceneManager.SetActiveScene(map);
        foreach (var (part, _) in _parts)
            if (part != null)
                part.enabled = false;
        foreach (var renderer in _world)
            if (renderer != null)
                renderer.forceRenderingOff = true;
#if URP
        if (active)
            _sky?.Apply();
        MapSky.Set(true);
#endif
        DynamicGI.UpdateEnvironment();
        _log.LogDebug($"Map travel: active scene {(active ? map.name : $"not set, still {SceneManager.GetActiveScene().name}")}, Haruna lights off");
    }

    public void Restore()
    {
        if (!Captured)
            return;
        if (_scene.IsValid() && _scene.isLoaded)
            SceneManager.SetActiveScene(_scene);
#if URP
        MapSky.Set(false);
#endif
        _sky?.Apply();
        foreach (var (part, enabled) in _parts)
            if (part != null)
                part.enabled = enabled;
        foreach (var renderer in _world)
            if (renderer != null)
                renderer.forceRenderingOff = false;
        if (_roads != null)
        {
            _roads.enabled = _roadsOn;
            var manager = FloatingOriginManager.Instance;
            if (manager != null && manager.shiftHandlers_ != null && !manager.shiftHandlers_.Contains(_roads))
                manager.shiftHandlers_ = manager.shiftHandlers_.Append(_roads).ToArray();
            manager?.CacheShiftHandlers();
            // the roads missed every shift made while they were out
            if (manager != null)
            {
                var missed = _roads.AccumulatedFloatingOriginOffset - manager.AccumulatedOriginOffset;
                if (missed.sqrMagnitude > 0.0001f)
                    _roads.ApplyFloatingOriginShift(missed);
                _log.LogDebug($"Map travel: roads caught up by {missed}, now {_roads.AccumulatedFloatingOriginOffset} against {manager.AccumulatedOriginOffset}");
            }
        }
        DynamicGI.UpdateEnvironment();
        Suspended = false;
        Unloading = false;
        _log.LogDebug($"Map travel: Haruna environment back, active scene {SceneManager.GetActiveScene().name}, roads {(_roads != null ? "back in the shift handlers" : "not found")}");
    }

    public void Clear()
    {
        Captured = false;
        Suspended = false;
        Streamed = false;
        Unloading = false;
        _parts.Clear();
        _world.Clear();
        _roads = null;
        _sky = null;
    }

    private sealed class Sky
    {
        private readonly Material _skybox = RenderSettings.skybox;
        private readonly AmbientMode _ambientMode = RenderSettings.ambientMode;
        private readonly Color _ambient = RenderSettings.ambientLight;
        private readonly Color _skyColor = RenderSettings.ambientSkyColor;
        private readonly Color _equator = RenderSettings.ambientEquatorColor;
        private readonly Color _groundColor = RenderSettings.ambientGroundColor;
        private readonly float _ambientIntensity = RenderSettings.ambientIntensity;
        private readonly SphericalHarmonicsL2 _probe = RenderSettings.ambientProbe;
        private readonly bool _fog = RenderSettings.fog;
        private readonly FogMode _fogMode = RenderSettings.fogMode;
        private readonly Color _fogColor = RenderSettings.fogColor;
        private readonly float _fogDensity = RenderSettings.fogDensity;
        private readonly float _fogStart = RenderSettings.fogStartDistance;
        private readonly float _fogEnd = RenderSettings.fogEndDistance;
        private readonly DefaultReflectionMode _reflectionMode = RenderSettings.defaultReflectionMode;
        private readonly Texture _reflection = RenderSettings.customReflectionTexture;
        private readonly float _reflectionIntensity = RenderSettings.reflectionIntensity;
        private readonly Light _sun = RenderSettings.sun;

        public void Apply()
        {
            RenderSettings.skybox = _skybox;
            RenderSettings.ambientMode = _ambientMode;
            RenderSettings.ambientLight = _ambient;
            RenderSettings.ambientSkyColor = _skyColor;
            RenderSettings.ambientEquatorColor = _equator;
            RenderSettings.ambientGroundColor = _groundColor;
            RenderSettings.ambientIntensity = _ambientIntensity;
            RenderSettings.ambientProbe = _probe;
            RenderSettings.fog = _fog;
            RenderSettings.fogMode = _fogMode;
            RenderSettings.fogColor = _fogColor;
            RenderSettings.fogDensity = _fogDensity;
            RenderSettings.fogStartDistance = _fogStart;
            RenderSettings.fogEndDistance = _fogEnd;
            RenderSettings.defaultReflectionMode = _reflectionMode;
            RenderSettings.customReflectionTexture = _reflection;
            RenderSettings.reflectionIntensity = _reflectionIntensity;
            RenderSettings.sun = _sun;
        }
    }
}
