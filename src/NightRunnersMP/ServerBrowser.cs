using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using NightRunnersMP.Shared;
using UnityEngine;

namespace NightRunnersMP;

internal sealed class ServerBrowser
{
    public sealed class Row
    {
        public ServerEntry Server;
        public bool Saved;
        public bool Unlisted;
        public bool Heard;
        public bool Asked;
        public int Ping = -1;
    }

    private const float RefreshSeconds = 20f;
    private const float AskSeconds = 5f;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

    private readonly Action<string, int> _ask;
    private readonly List<Row> _rows = new();
    private Task<List<ServerEntry>> _fetch;
    private float _nextRefresh;
    private float _nextAsk;
    private float _askedAt;
    private bool _loaded;
    private Row _typed;

    public IReadOnlyList<Row> Rows => _rows;

    public string Status { get; private set; } = "";

    public ServerBrowser(Action<string, int> ask) => _ask = ask;

    public void Refresh()
    {
        _nextRefresh = Time.unscaledTime + RefreshSeconds;
        if (_fetch != null)
            return;
        if (ServerList.DefaultUrl.Length == 0)
        {
            Status = "No server list in this build, only your saved server shows.";
            Fill(new List<ServerEntry>());
            return;
        }
        if (!_loaded)
            Status = "Getting the server list...";
        // off the game's thread, nothing in here may touch the game
        _fetch = Task.Run(Fetch);
    }

    private static async Task<List<ServerEntry>> Fetch() =>
        ServerList.Parse(await Http.GetStringAsync(ServerList.DefaultUrl + ServerList.Path));

    public static async Task<bool> Listed(string host, int port)
    {
        var servers = await Task.Run(Fetch);
        return servers.Exists(s => s.Port == port && string.Equals(s.Host, host, StringComparison.OrdinalIgnoreCase));
    }

    public void Tick()
    {
        var now = Time.unscaledTime;
        if (_fetch is { IsCompleted: true })
        {
            if (_fetch.IsCompletedSuccessfully)
            {
                Fill(_fetch.Result);
                Status = _rows.Count == 0 ? "No servers up right now." : "Click a server twice to join.";
            }
            else
            {
                Status = "Couldn't get the server list, check your connection.";
                if (!_loaded)
                    Fill(new List<ServerEntry>());
            }
            _fetch = null;
        }
        if (now >= _nextRefresh)
            Refresh();
        if (now < _nextAsk)
            return;
        _nextAsk = now + AskSeconds;
        _askedAt = now;
        foreach (var row in _rows)
        {
            row.Asked = true;
            _ask(row.Server.Host, row.Server.Port);
        }
    }

    public int Add(string host, int port)
    {
        var at = _rows.FindIndex(r => r.Server.Host == host && r.Server.Port == port);
        if (at >= 0)
            return at;
        if (_typed != null)
            _rows.Remove(_typed);
        _typed = Unlisted(host, port, "Typed address", false);
        _rows.Insert(0, _typed);
        _nextAsk = 0f;
        return 0;
    }

    private static Row Unlisted(string host, int port, string name, bool saved) => new()
    {
        Server = new ServerEntry { Host = host, Port = port, Name = name, Max = Protocol.MaxPlayers, Protocol = Protocol.Version, Oldest = Protocol.Version },
        Saved = saved,
        Unlisted = true,
    };

    public void Heard(IPEndPoint from, int online, int max)
    {
        var address = from.Address.ToString();
        foreach (var row in _rows)
        {
            if (row.Server.Port != from.Port || IPAddress.TryParse(row.Server.Host, out _) && row.Server.Host != address)
                continue;
            row.Server.Players = online;
            row.Server.Max = max;
            // the garage tv asks the saved server too, those answers have no time to go by
            if (row.Asked)
                row.Ping = Mathf.RoundToInt((Time.unscaledTime - _askedAt) * 1000f);
            row.Asked = false;
            row.Heard = true;
        }
    }

    private void Fill(List<ServerEntry> servers)
    {
        var old = new List<Row>(_rows);
        _rows.Clear();
        var saved = false;
        foreach (var server in servers)
        {
            var mine = server.Host == NetBehaviour.Host && server.Port == NetBehaviour.Port;
            saved |= mine;
            _rows.Add(new Row { Server = server, Saved = mine });
        }
        if (!saved && !NetBehaviour.LocalHost)
            _rows.Insert(0, Unlisted(NetBehaviour.Host, NetBehaviour.Port, "Saved server", true));
        if (_typed != null && _rows.Exists(r => r.Server.Host == _typed.Server.Host && r.Server.Port == _typed.Server.Port))
            _typed = null;
        if (_typed != null)
            _rows.Insert(0, _typed);
        foreach (var row in _rows)
        {
            var before = old.Find(o => o.Server.Host == row.Server.Host && o.Server.Port == row.Server.Port);
            if (before == null)
                continue;
            row.Heard = before.Heard;
            row.Ping = before.Ping;
            if (before.Heard)
            {
                row.Server.Players = before.Server.Players;
                row.Server.Max = before.Server.Max;
            }
        }
        _loaded = true;
        _nextAsk = 0f;
    }
}
