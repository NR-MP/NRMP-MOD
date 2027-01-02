using System;
using System.Collections.Generic;
using LiteNetLib.Utils;

namespace NightRunnersMP.Shared;

// 0.3.0 doesn't send this, older servers skip it
public static class PluginList
{
    public const int Max = 200;
    public const int MaxText = 80;

    public static void WriteAll(NetDataWriter writer, IReadOnlyList<(string Id, string Name)> plugins)
    {
        var count = Math.Min(plugins.Count, Max);
        writer.Put((byte)count);
        for (var i = 0; i < count; i++)
        {
            writer.Put(Cut(plugins[i].Id));
            writer.Put(Cut(plugins[i].Name));
        }
    }

    public static bool TryReadAll(NetDataReader reader, out List<(string Id, string Name)> plugins)
    {
        plugins = new List<(string, string)>();
        if (!reader.TryGetByte(out var count) || count > Max)
            return false;
        for (var i = 0; i < count; i++)
        {
            if (!Wire.TryText(reader, MaxText, out var id) || !Wire.TryText(reader, MaxText, out var name))
                return false;
            plugins.Add((id, name));
        }
        return true;
    }

    private static string Cut(string text) => (text ?? "").Length > MaxText ? text.Substring(0, MaxText) : text ?? "";
}
