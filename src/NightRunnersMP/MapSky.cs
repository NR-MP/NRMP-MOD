#if URP
using System.Collections.Generic;
using HarmonyLib;
using PlanetJem.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace NightRunnersMP;

internal static class MapSky
{
    public static bool On;
    public static float Dim = 0.12f;

    private static readonly string[] Linear = { "unity_SHAr", "unity_SHAg", "unity_SHAb" };
    private static readonly string[] Quadratic = { "unity_SHBr", "unity_SHBg", "unity_SHBb" };
    private static readonly List<Renderer> Renderers = new();

    private static SphericalHarmonicsL2 _seen;

    public static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(SkySystem), nameof(SkySystem.LateUpdate)), postfix: new HarmonyMethod(typeof(MapSky), nameof(Follow)));
    }

    public static void Add(GameObject root)
    {
        foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
        {
            renderer.lightProbeUsage = LightProbeUsage.CustomProvided;
            // with a property block the object motion vectors come out wrong and motion blur smears the whole map
            renderer.motionVectorGenerationMode = MotionVectorGenerationMode.Camera;
            Renderers.Add(renderer);
        }
    }

    public static void Set(bool on)
    {
        On = on;
        if (!on)
            Renderers.Clear();
        Renderers.RemoveAll(r => r == null);
        Apply();
        SkySystem.RequestRefresh();
    }

    private static void Follow()
    {
        if (On && RenderSettings.ambientProbe != _seen)
            Apply();
    }

    // the sky's ambient probe is far too bright for a map, and the sky is lit by it too, so only the map gets a darker copy
    private static void Apply()
    {
        _seen = RenderSettings.ambientProbe;
        var probe = _seen * Dim;
        var block = new MaterialPropertyBlock();
        foreach (var renderer in Renderers)
        {
            if (renderer == null)
                continue;
            renderer.GetPropertyBlock(block);
            for (var c = 0; c < 3; c++)
            {
                block.SetVector(Linear[c], new Vector4(probe[c, 3], probe[c, 1], probe[c, 2], probe[c, 0] - probe[c, 6]));
                block.SetVector(Quadratic[c], new Vector4(probe[c, 4], probe[c, 5], probe[c, 6] * 3f, probe[c, 7]));
            }
            block.SetVector("unity_SHC", new Vector4(probe[0, 8], probe[1, 8], probe[2, 8], 1f));
            renderer.SetPropertyBlock(block);
        }
    }
}
#endif
