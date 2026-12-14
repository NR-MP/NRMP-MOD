#if URP
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace NightRunnersMP;

internal static class MapShaders
{
    private const string LitName = "Universal Render Pipeline/Lit";
    private const float Opaque = 0f;
    private const float Cutout = 1f;
    private const float Fade = 2f;

    private static readonly string[] Drawn = { "UniversalForward", "UniversalForwardOnly", "UniversalGBuffer", "SRPDefaultUnlit" };
    private static readonly Dictionary<IntPtr, bool> Known = new();

    private static Shader _lit;

    public static bool Find()
    {
        if (_lit != null)
            return true;
        // every game bundle carries its own stripped copy of the shader, the world's one has the cutout variants
        Material plain = null;
        foreach (var renderer in UnityEngine.Object.FindObjectsOfType<Renderer>())
        {
            var material = renderer.sharedMaterial;
            if (material == null || material.shader == null || material.shader.name != LitName)
                continue;
            plain ??= material;
            if (!material.IsKeywordEnabled("_ALPHATEST_ON"))
                continue;
            _lit = material.shader;
            break;
        }
        if (_lit == null)
            _lit = plain != null ? plain.shader : Shader.Find(LitName);
        if (_lit == null)
            return false;
        _lit.hideFlags |= HideFlags.DontUnloadUnusedAsset;
        return true;
    }

    public static int Convert(GameObject root)
    {
        if (_lit == null)
            return 0;
        var done = new HashSet<IntPtr>();
        var converted = 0;
        foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
        {
            foreach (var material in renderer.sharedMaterials)
            {
                if (material == null || material.shader == null || !done.Add(material.Pointer) || Draws(material.shader))
                    continue;
                Convert(material);
                converted++;
            }
        }
        return converted;
    }

    // URP skips a shader with none of its own passes without drawing anything, isSupported still says true
    private static bool Draws(Shader shader)
    {
        if (Known.TryGetValue(shader.Pointer, out var known))
            return known;
        var draws = false;
        var tag = new ShaderTagId("LightMode");
        for (var i = 0; i < shader.passCount && !draws; i++)
        {
            var mode = shader.FindPassTagValue(i, tag).name;
            draws = string.IsNullOrEmpty(mode) || Drawn.Contains(mode);
        }
        Known[shader.Pointer] = draws;
        return draws;
    }

    private static void Convert(Material material)
    {
        var texture = Texture(material, "_MainTex");
        var scale = texture != null ? material.GetTextureScale("_MainTex") : Vector2.one;
        var offset = texture != null ? material.GetTextureOffset("_MainTex") : Vector2.zero;
        var color = material.HasProperty("_Color") ? material.GetColor("_Color") : Color.white;
        var mode = Float(material, "_Mode", Opaque);
        var cutoff = Float(material, "_Cutoff", 0.5f);
        var smoothness = Float(material, "_Glossiness", 0f);
        var metallic = Float(material, "_Metallic", 0f);
        var metallicMap = Texture(material, "_MetallicGlossMap");
        var normal = Texture(material, "_BumpMap");
        var normalScale = Float(material, "_BumpScale", 1f);
        var occlusion = Texture(material, "_OcclusionMap");
        var emissionMap = Texture(material, "_EmissionMap");
        var emission = material.HasProperty("_EmissionColor") && material.IsKeywordEnabled("_EMISSION") ? material.GetColor("_EmissionColor") : Color.black;
        var lit = emission.maxColorComponent > 0f;

        material.shader = _lit;
        material.shaderKeywords = Array.Empty<string>();

        material.SetTexture("_BaseMap", texture);
        material.SetTextureScale("_BaseMap", scale);
        material.SetTextureOffset("_BaseMap", offset);
        material.SetColor("_BaseColor", color);
        material.SetFloat("_Smoothness", smoothness);
        material.SetFloat("_Metallic", metallic);
        material.SetFloat("_WorkflowMode", 1f);
        material.SetFloat("_Cull", (float)CullMode.Back);
        Keyword(material, "_METALLICSPECGLOSSMAP", metallicMap != null);
        if (metallicMap != null)
            material.SetTexture("_MetallicGlossMap", metallicMap);
        Keyword(material, "_NORMALMAP", normal != null);
        if (normal != null)
        {
            material.SetTexture("_BumpMap", normal);
            material.SetFloat("_BumpScale", normalScale);
        }
        Keyword(material, "_OCCLUSIONMAP", occlusion != null);
        if (occlusion != null)
            material.SetTexture("_OcclusionMap", occlusion);
        Keyword(material, "_EMISSION", lit);
        material.SetColor("_EmissionColor", emission);
        if (lit)
            material.SetTexture("_EmissionMap", emissionMap);
        material.globalIlluminationFlags = lit ? MaterialGlobalIlluminationFlags.BakedEmissive : MaterialGlobalIlluminationFlags.EmissiveIsBlack;

        var clip = mode == Cutout;
        var blend = mode >= Fade;
        material.SetFloat("_Cutoff", cutoff);
        material.SetFloat("_AlphaClip", clip ? 1f : 0f);
        Keyword(material, "_ALPHATEST_ON", clip);
        material.SetFloat("_Surface", blend ? 1f : 0f);
        material.SetFloat("_Blend", mode == Fade ? 0f : 1f);
        Keyword(material, "_SURFACE_TYPE_TRANSPARENT", blend);
        Keyword(material, "_ALPHAPREMULTIPLY_ON", mode > Fade);
        material.SetFloat("_SrcBlend", (float)(!blend ? BlendMode.One : mode == Fade ? BlendMode.SrcAlpha : BlendMode.One));
        material.SetFloat("_DstBlend", (float)(blend ? BlendMode.OneMinusSrcAlpha : BlendMode.Zero));
        material.SetFloat("_SrcBlendAlpha", 1f);
        material.SetFloat("_DstBlendAlpha", (float)(blend ? BlendMode.OneMinusSrcAlpha : BlendMode.Zero));
        material.SetFloat("_ZWrite", blend ? 0f : 1f);
        material.SetShaderPassEnabled("DepthOnly", !blend);
        material.SetShaderPassEnabled("ShadowCaster", !blend);
        material.SetOverrideTag("RenderType", blend ? "Transparent" : clip ? "TransparentCutout" : "Opaque");
        material.renderQueue = (int)(blend ? RenderQueue.Transparent : clip ? RenderQueue.AlphaTest : RenderQueue.Geometry);
    }

    private static Texture Texture(Material material, string name) => material.HasProperty(name) ? material.GetTexture(name) : null;

    private static float Float(Material material, string name, float fallback) => material.HasProperty(name) ? material.GetFloat(name) : fallback;

    private static void Keyword(Material material, string name, bool on)
    {
        if (on)
            material.EnableKeyword(name);
        else
            material.DisableKeyword(name);
    }
}
#endif
