#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NightRunnersMP;

// road lines of the custom maps, drawn as the pictures for the minimap and the pause map
internal sealed class RoadPictures
{
    public struct Point
    {
        public float X, Z, Left, Right;
    }

    public sealed class Picture
    {
        public int Width, Height, Mips;
        public float MinX, MinZ, SizeX, SizeZ;
        // RGBA, biggest mip first
        public byte[] Pixels;
    }

    public static readonly byte[] Ground = { 45, 71, 57 };
    private static readonly byte[] Verge = { 54, 85, 67 };
    private static readonly byte[] Outline = { 24, 40, 33 };
    private static readonly byte[] Road = { 206, 176, 90 };
    private const byte MiniGround = 40;
    private const byte MiniRoad = 87;
    private const float VergeMetres = 40f;
    private const float VergeFade = 25f;
    private const float Margin = 80f;
    private const int MaxSize = 4096;

    private readonly List<Point[]> _roads = new();

    public float MinX { get; private set; } = float.MaxValue;
    public float MinZ { get; private set; } = float.MaxValue;
    public float MaxX { get; private set; } = float.MinValue;
    public float MaxZ { get; private set; } = float.MinValue;

    public static Dictionary<string, RoadPictures> Load(Stream packed)
    {
        using var reader = new BinaryReader(new DeflateStream(packed, CompressionMode.Decompress), Encoding.UTF8);
        var maps = new Dictionary<string, RoadPictures>();
        for (var left = reader.ReadInt32(); left > 0; left--)
        {
            var map = maps[reader.ReadString()] = new RoadPictures();
            for (var roads = reader.ReadInt32(); roads > 0; roads--)
            {
                var points = new Point[reader.ReadInt32()];
                for (var i = 0; i < points.Length; i++)
                {
                    var point = new Point { X = reader.ReadSingle(), Z = reader.ReadSingle(), Left = reader.ReadSingle(), Right = reader.ReadSingle() };
                    points[i] = point;
                    map.MinX = Math.Min(map.MinX, point.X);
                    map.MinZ = Math.Min(map.MinZ, point.Z);
                    map.MaxX = Math.Max(map.MaxX, point.X);
                    map.MaxZ = Math.Max(map.MaxZ, point.Z);
                }
                map._roads.Add(points);
            }
        }
        return maps;
    }

    public Picture PauseMap() => Draw(1.25f, (cover, width, height, scale, pixels, at) =>
    {
        Fill(pixels, at, width * height, Ground, 255);
        Stroke(cover, width, height, half => (half + VergeMetres) * scale, Math.Max(1f, VergeFade * scale));
        Blend(cover, width * height, pixels, at, Verge);
        Stroke(cover, width, height, half => Math.Max(half * scale, 1.4f) + Math.Max(1.2f, 1.6f * scale), 1f);
        Blend(cover, width * height, pixels, at, Outline);
        Stroke(cover, width, height, half => Math.Max(half * scale, 1.4f), 1f);
        Blend(cover, width * height, pixels, at, Road);
    });

    public Picture Minimap() => Draw(1f, (cover, width, height, scale, pixels, at) =>
    {
        Stroke(cover, width, height, half => Math.Max(half * scale, 1.5f), 1f);
        for (var i = 0; i < width * height; i++)
        {
            var grey = (byte)(MiniGround + (MiniRoad - MiniGround) * cover[i] / 255);
            pixels[at++] = grey;
            pixels[at++] = grey;
            pixels[at++] = grey;
            pixels[at++] = cover[i];
        }
    });

    private delegate void Layers(byte[] cover, int width, int height, float scale, byte[] pixels, int at);

    // every mip gets drawn on its own with a least road width, a scaled down one would lose the road
    private Picture Draw(float scale, Layers layers)
    {
        var sizeX = MaxX - MinX + 2f * Margin;
        var sizeZ = MaxZ - MinZ + 2f * Margin;
        scale = Math.Min(scale, MaxSize / Math.Max(sizeX, sizeZ));
        var picture = new Picture { Width = (int)(sizeX * scale), Height = (int)(sizeZ * scale), MinX = MinX - Margin, MinZ = MinZ - Margin, SizeX = sizeX, SizeZ = sizeZ };
        var total = 0;
        for (int width = picture.Width, height = picture.Height;; width = Math.Max(1, width >> 1), height = Math.Max(1, height >> 1))
        {
            total += width * height * 4;
            picture.Mips++;
            if (width == 1 && height == 1)
                break;
        }
        picture.Pixels = new byte[total];
        var cover = new byte[picture.Width * picture.Height];
        for (int mip = 0, at = 0; mip < picture.Mips; mip++)
        {
            var width = Math.Max(1, picture.Width >> mip);
            var height = Math.Max(1, picture.Height >> mip);
            layers(cover, width, height, scale / (1 << mip), picture.Pixels, at);
            at += width * height * 4;
        }
        return picture;
    }

    private void Stroke(byte[] cover, int width, int height, Func<float, float> radius, float fade)
    {
        Array.Clear(cover, 0, width * height);
        var scaleX = width / (MaxX - MinX + 2f * Margin);
        var scaleZ = height / (MaxZ - MinZ + 2f * Margin);
        foreach (var road in _roads)
        {
            for (var i = 0; i + 1 < road.Length; i++)
            {
                var ax = (road[i].X - MinX + Margin) * scaleX;
                var az = (road[i].Z - MinZ + Margin) * scaleZ;
                var dx = (road[i + 1].X - road[i].X) * scaleX;
                var dz = (road[i + 1].Z - road[i].Z) * scaleZ;
                var from = radius((road[i].Left + road[i].Right) / 2f);
                var to = radius((road[i + 1].Left + road[i + 1].Right) / 2f);
                var reach = Math.Max(from, to) + fade;
                var length = dx * dx + dz * dz;
                var left = Math.Max(0, (int)(Math.Min(ax, ax + dx) - reach));
                var right = Math.Min(width - 1, (int)(Math.Max(ax, ax + dx) + reach));
                var bottom = Math.Max(0, (int)(Math.Min(az, az + dz) - reach));
                var top = Math.Min(height - 1, (int)(Math.Max(az, az + dz) + reach));
                for (var y = bottom; y <= top; y++)
                {
                    for (var x = left; x <= right; x++)
                    {
                        var px = x + 0.5f - ax;
                        var pz = y + 0.5f - az;
                        var along = length > 0f ? Math.Clamp((px * dx + pz * dz) / length, 0f, 1f) : 0f;
                        px -= along * dx;
                        pz -= along * dz;
                        var inside = (from + (to - from) * along - MathF.Sqrt(px * px + pz * pz)) / fade + 0.5f;
                        var value = (byte)(Math.Clamp(inside, 0f, 1f) * 255f);
                        if (value > cover[y * width + x])
                            cover[y * width + x] = value;
                    }
                }
            }
        }
    }

    private static void Fill(byte[] pixels, int at, int count, byte[] color, byte alpha)
    {
        for (var i = 0; i < count; i++)
        {
            pixels[at++] = color[0];
            pixels[at++] = color[1];
            pixels[at++] = color[2];
            pixels[at++] = alpha;
        }
    }

    private static void Blend(byte[] cover, int count, byte[] pixels, int at, byte[] color)
    {
        for (var i = 0; i < count; i++)
        {
            if (cover[i] == 0)
                continue;
            for (var c = 0; c < 3; c++)
            {
                var under = pixels[at + i * 4 + c];
                pixels[at + i * 4 + c] = (byte)(under + (color[c] - under) * cover[i] / 255);
            }
        }
    }
}
#endif
