using System;
using System.Collections.Generic;
using System.Text.Json;

namespace NightRunnersMP.Shared;

public sealed class ServerEntry
{
    public string Host;
    public int Port;
    public string Name;
    public int Players;
    public int Max;
    public bool Password;
    public bool Ranked;
    public int Protocol;
    public int Oldest;
    public string Version;
    // player minutes since the last heartbeat, only ever sent
    public int Minutes;
    // different people, ever and in the last day
    public (int Ever, int Today)? Joined;

    public bool Fits(int protocol) => protocol >= Oldest && protocol <= Protocol;
}

public static class ServerList
{
    // the worker in server-list/, empty till it is deployed
    public const string DefaultUrl = "https://nrmp.jp.net";
    public const string Path = "/v1/servers";
    public const int MaxNameLength = 48;

    public static string Heartbeat(ServerEntry server)
    {
        var body = new Dictionary<string, object>
        {
            ["port"] = server.Port,
            ["name"] = server.Name,
            ["players"] = server.Players,
            ["max"] = server.Max,
            ["password"] = server.Password,
            ["protocol"] = server.Protocol,
            ["oldest"] = server.Oldest,
            ["version"] = server.Version ?? "",
            ["minutes"] = server.Minutes,
        };
        if (server.Joined is { } joined)
        {
            body["joined"] = joined.Ever;
            body["joinedToday"] = joined.Today;
        }
        return JsonSerializer.Serialize(body);
    }

    public static List<ServerEntry> Parse(string json)
    {
        var servers = new List<ServerEntry>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("servers", out var rows) || rows.ValueKind != JsonValueKind.Array)
            return servers;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object)
                continue;
            var server = new ServerEntry
            {
                Host = Text(row, "host"),
                Port = Number(row, "port"),
                Name = SafeText.Clean(Text(row, "name"), MaxNameLength),
                Players = Number(row, "players"),
                Max = Number(row, "max"),
                Password = row.TryGetProperty("password", out var p) && p.ValueKind == JsonValueKind.True,
                Ranked = row.TryGetProperty("ranked", out var r) && r.ValueKind == JsonValueKind.True,
                Protocol = Number(row, "protocol"),
                Oldest = Number(row, "oldest"),
                Version = SafeText.Clean(Text(row, "version"), 16),
            };
            if (System.Net.IPAddress.TryParse(server.Host, out _) && server.Port is > 0 and <= 65535 && server.Name.Length > 0)
                servers.Add(server);
        }
        return servers;
    }

    private static string Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";

    private static int Number(JsonElement row, string name) =>
        row.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
}
