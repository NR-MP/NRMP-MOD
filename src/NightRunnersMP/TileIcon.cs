#if GAME_ONLINE
using UnityEngine;

namespace NightRunnersMP;

internal static class TileIcon
{
    private const int Size = 64;
    private const int Fine = 4;
    // the game's own icons keep this much of the tile free
    private const float Fill = 0.78f;
    private const float Lift = 3f;

    // white shapes on a 64 grid, y up, where two outlines overlap there is a hole
    public static Sprite Draw(params (float X, float Y)[][] outlines)
    {
        var texture = new Texture2D(Size, Size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var hits = 0;
                for (var part = 0; part < Fine * Fine; part++)
                    if (Inside(outlines, Grid(x + (part % Fine + 0.5f) / Fine), Grid(y - Lift + (part / Fine + 0.5f) / Fine)))
                        hits++;
                texture.SetPixel(x, y, new Color(1f, 1f, 1f, hits / (float)(Fine * Fine)));
            }
        }
        texture.Apply();
        texture.hideFlags = HideFlags.HideAndDontSave;
        var sprite = Sprite.Create(texture, new Rect(0, 0, Size, Size), new Vector2(0.5f, 0.5f));
        sprite.hideFlags = HideFlags.HideAndDontSave;
        return sprite;
    }

    private static float Grid(float pixel) => (pixel - Size * 0.5f) / Fill + Size * 0.5f;

    private static bool Inside((float X, float Y)[][] outlines, float x, float y)
    {
        var inside = false;
        foreach (var outline in outlines)
        {
            for (int i = 0, j = outline.Length - 1; i < outline.Length; j = i++)
            {
                var (a, b) = (outline[i], outline[j]);
                if (a.Y > y != b.Y > y && x < (b.X - a.X) * (y - a.Y) / (b.Y - a.Y) + a.X)
                    inside = !inside;
            }
        }
        return inside;
    }
}
#endif
