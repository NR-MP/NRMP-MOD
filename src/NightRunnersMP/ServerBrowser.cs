using System;
using System.Collections.Generic;
using System.IO;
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
        public bool Old;
        public int Ping = -1;
    }

    private const float RefreshSeconds = 20f;
    private const float AskSeconds = 5f;
    private const float OldListSeconds = 4f;
    private const string FileName = "nrmp-servers.json";

    private readonly Action<string, int> _ask;
    private readonly List<Row> _rows = new();
    private Task<List<ServerEntry>> _fetch;
    private readonly string _file;
    private float _fetchedAt;
    private float _nextRefresh;
    private float _nextAsk;
    private float _askedAt;
    private bool _loaded;
    private bool _triedOld;
    private Row _typed;

    public IReadOnlyList<Row> Rows => _rows;

    public string Status { get; private set; } = "";

    public ServerBrowser(Action<string, int> ask, string folder)
    {
        _ask = ask;
        _file = Path.Combine(folder, FileName);
    }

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
        _fetchedAt = Time.unscaledTime;
        _fetch = Task.Run(async () =>
        {
            var json = await Fetch();
            var servers = ServerList.Parse(json);
            if (servers.Count > 0)
                Keep(json);
            return servers;
        });
    }

    private static async Task<string> Fetch()
    {
        using var answer = await Web.Send("server list", () => new HttpRequestMessage(HttpMethod.Get, ServerList.DefaultUrl + ServerList.Path));
        answer.EnsureSuccessStatusCode();
        return await answer.Content.ReadAsStringAsync();
    }

    private void Keep(string json)
    {
        try
        {
            File.WriteAllText(_file, json);
        }
        catch (Exception e)
        {
            Web.Log?.LogWarning($"Couldn't keep the server list: {e.Message}");
        }
    }

    private bool FillOld()
    {
        try
        {
            var servers = File.Exists(_file) ? ServerList.Parse(File.ReadAllText(_file)) : new List<ServerEntry>();
            if (servers.Count == 0)
                return false;
            Fill(servers, true);
            Status = "The website is slow to answer, these are the servers from last time.";
            return true;
        }
        catch (Exception e)
        {
            Web.Log?.LogWarning($"Couldn't read the kept server list: {e.Message}");
            return false;
        }
    }

    public static async Task<bool> Listed(string host, int port)
    {
        var servers = ServerList.Parse(await Task.Run(Fetch));
        return servers.Exists(s => s.Port == port && string.Equals(s.Host, host, StringComparison.OrdinalIgnoreCase));
    }

    public static async Task<bool> Ranked(string host, int port)
    {
        var servers = ServerList.Parse(await Task.Run(Fetch));
        return servers.Exists(s => s.Ranked && s.Port == port && s.Host == host);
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
                if (!_loaded && !FillOld())
                    Fill(new List<ServerEntry>());
                Status = _rows.Exists(r => r.Old) ? "Couldn't get the server list, these are the servers from last time." : "Couldn't get the server list, check your connection.";
            }
            _fetch = null;
        }
        else if (_fetch != null && !_loaded && !_triedOld && now - _fetchedAt > OldListSeconds)
        {
            _triedOld = true;
            FillOld();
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

    private void Fill(List<ServerEntry> servers, bool kept = false)
    {
        var old = new List<Row>(_rows);
        _rows.Clear();
        var saved = false;
        foreach (var server in servers)
        {
            var mine = server.Host == NetBehaviour.Host && server.Port == NetBehaviour.Port;
            saved |= mine;
            _rows.Add(new Row { Server = server, Saved = mine, Old = kept });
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
