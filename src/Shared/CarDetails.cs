using System;
using LiteNetLib.Utils;

namespace NightRunnersMP.Shared;

public struct CarDetails
{
    public const int Max = 24;
    public const int MaxName = 48;

    public static void WriteAsk(NetDataWriter writer, ushort number, string[] names)
    {
        writer.Put(number);
        writer.Put((byte)names.Length);
        foreach (var name in names)
            writer.Put(name);
    }

    public static bool TryReadAsk(NetDataReader reader, out ushort number, out string[] names)
    {
        names = Array.Empty<string>();
        if (!reader.TryGetUShort(out number) || !reader.TryGetByte(out var count) || count > Max)
            return false;
        var found = new string[count];
        for (var i = 0; i < count; i++)
        {
            if (!Wire.TryText(reader, MaxName, out found[i]))
                return false;
        }
        names = found;
        return true;
    }

    // NaN = this game doesn't have it
    public static void WriteAnswer(NetDataWriter writer, ushort number, uint timeMs, float[] values)
    {
        writer.Put(number);
        writer.Put(timeMs);
        writer.Put((byte)values.Length);
        foreach (var value in values)
            writer.Put(value);
    }

    public static bool TryReadAnswer(NetDataReader reader, out ushort number, out uint timeMs, out float[] values)
    {
        timeMs = 0;
        values = Array.Empty<float>();
        if (!reader.TryGetUShort(out number) || !reader.TryGetUInt(out timeMs) || !reader.TryGetByte(out var count) || count > Max || reader.AvailableBytes < count * sizeof(float))
            return false;
        values = new float[count];
        for (var i = 0; i < count; i++)
            values[i] = reader.GetFloat();
        return true;
    }
}
