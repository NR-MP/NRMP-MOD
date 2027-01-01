#if GAME_ONLINE
using System;
using System.IO;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using PlanetJem.UI.PauseMap;
using UnityEngine;

namespace NightRunnersMP;

// the NRMP logo as a sticker on the pause menu's gps unit, painted into a copy of the unit's own texture
internal static class GpsSticker
{
    // where the top left of the bezel sits in STRADA_ATLAS_ALB, the strip is about 0.06 high
    private const float U = 0.078f;
    private const float V = 0.833f;
    private const float Width = 0.07f;
    private const float Angle = -8f;
    private const int Sharper = 2;
    private const int Taps = 4;
    private const float Opacity = 0.94f;

    private static ConfigEntry<bool> _enabled;
    private static ManualLogSource _log;
    private static Texture2D _painted;

    public static void Install(Harmony harmony, ConfigFile config, ManualLogSource log)
    {
        _log = log;
        _enabled = config.Bind("Gps", "Sticker", true, "The NRMP sticker on the pause menu's GPS unit.");
        if (_enabled.Value)
            harmony.Patch(AccessTools.Method(typeof(PauseMapDevice), "Awake"), postfix: new HarmonyMethod(typeof(GpsSticker), nameof(Stick)));
    }

    private static void Stick(PauseMapDevice __instance)
    {
        try
        {
            Material body = null;
            foreach (var renderer in __instance.model_.GetComponentsInChildren<Renderer>(true))
                if (renderer.sharedMaterial != null && renderer.sharedMaterial.name.StartsWith("GPS_Navigator_Body"))
                    body = renderer.sharedMaterial;
            if (body == null)
            {
                _log.LogWarning("Gps sticker: the unit has no body material, left as it is");
                return;
            }
            var skin = body.GetTexture("_BaseMap");
            if (skin == null || (_painted != null && skin.Pointer == _painted.Pointer))
                return;
            if (_painted == null)
                _painted = Paint(skin);
            if (_painted != null)
                body.SetTexture("_BaseMap", _painted);
        }
        catch (Exception e)
        {
            _log.LogError($"Gps sticker: {e}");
        }
    }

    private static Texture2D Paint(Texture skin)
    {
        var path = Path.Combine(Path.GetDirectoryName(typeof(Plugin).Assembly.Location), "ui", "sticker.png");
        if (!File.Exists(path))
        {
            _log.LogWarning($"Gps sticker: {path} is missing");
            return null;
        }
        var art = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        if (!ImageConversion.LoadImage(art, File.ReadAllBytes(path)))
        {
            UnityEngine.Object.Destroy(art);
            _log.LogWarning("Gps sticker: sticker.png is not a picture");
            return null;
        }
        var logo = art.GetPixels32();
        int logoWidth = art.width, logoHeight = art.height;
        UnityEngine.Object.Destroy(art);

        // the game's texture can't be read, so it goes through a render texture
        int width = skin.width * Sharper, height = skin.height * Sharper;
        var target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        Graphics.Blit(skin, target);
        var before = RenderTexture.active;
        RenderTexture.active = target;
        var painted = new Texture2D(width, height, TextureFormat.RGBA32, true) { hideFlags = HideFlags.HideAndDontSave, name = "NRMP_" + skin.name };
        painted.ReadPixels(new Rect(0, 0, width, height), 0, 0);
        RenderTexture.active = before;
        RenderTexture.ReleaseTemporary(target);
        painted.wrapMode = skin.wrapMode;
        painted.filterMode = skin.filterMode;
        painted.anisoLevel = Mathf.Max(skin.anisoLevel, 4);

        var pixels = painted.GetPixels32();
        var flat = Brightness(pixels[(int)(V * height) * width + (int)(U * width)]);
        float centerX = U * width, centerY = V * height, across = Width * width, up = across * logoHeight / logoWidth;
        float cos = Mathf.Cos(Angle * Mathf.Deg2Rad), sin = Mathf.Sin(Angle * Mathf.Deg2Rad);
        var reach = Mathf.CeilToInt(across);
        for (var y = Math.Max(0, (int)centerY - reach); y < Math.Min(height, (int)centerY + reach); y++)
        {
            for (var x = Math.Max(0, (int)centerX - reach); x < Math.Min(width, (int)centerX + reach); x++)
            {
                float red = 0, green = 0, blue = 0, cover = 0;
                for (var tap = 0; tap < Taps * Taps; tap++)
                {
                    var dx = x + (tap % Taps + 0.5f) / Taps - centerX;
                    var dy = y + (tap / Taps + 0.5f) / Taps - centerY;
                    var lx = (int)Mathf.Floor(((dx * cos + dy * sin) / across + 0.5f) * logoWidth);
                    var ly = (int)Mathf.Floor(((dy * cos - dx * sin) / up + 0.5f) * logoHeight);
                    if (lx < 0 || lx >= logoWidth || ly < 0 || ly >= logoHeight)
                        continue;
                    var texel = logo[ly * logoWidth + lx];
                    var alpha = texel.a / 255f;
                    red += texel.r * alpha;
                    green += texel.g * alpha;
                    blue += texel.b * alpha;
                    cover += alpha;
                }
                if (cover <= 0)
                    continue;
                const float taps = Taps * Taps;
                var under = pixels[y * width + x];
                var rest = 1f - cover / taps * Opacity;
                // the plastic's own grain stays visible in the sticker
                var grain = Mathf.Clamp(Brightness(under) / flat, 0.7f, 1.3f) * Opacity / taps;
                pixels[y * width + x] = new Color32(Channel(red * grain + under.r * rest), Channel(green * grain + under.g * rest), Channel(blue * grain + under.b * rest), under.a);
            }
        }
        painted.SetPixels32(pixels);
        painted.Apply(true, true);
        _log.LogInfo($"Gps sticker: painted on {skin.name}, {width}x{height}");
        return painted;
    }

    private static float Brightness(Color32 color) => Mathf.Max(1f, (color.r + color.g + color.b) / 3f);

    private static byte Channel(float value) => (byte)Mathf.Clamp(value, 0f, 255f);
}
#endif
