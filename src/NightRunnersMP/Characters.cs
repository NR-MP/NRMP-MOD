using System;
using System.Collections.Generic;
using System.Text;
using BepInEx.Configuration;
using BepInEx.Logging;
using NightRunnersMP.Shared;
using PlanetJem.Pooling;
using UnityEngine;

namespace NightRunnersMP;

// who others see when i'm on foot. no player body in the game, so it's one of the crowd's figures, named by crew and pool id
internal static class Characters
{
    public const int MaxIdLength = 64;
    private const int CrewCount = 14;
    private const string NamePrefix = "character_";

    public readonly struct Row
    {
        public readonly byte Crew;
        public readonly string Id;
        public readonly string Name;
        public readonly string CrewName;

        public Row(byte crew, string id, string name, string crewName)
        {
            Crew = crew;
            Id = id;
            Name = name;
            CrewName = crewName;
        }
    }

    public static ConfigEntry<int> Crew;
    public static ConfigEntry<string> Id;
    public static readonly List<Row> Rows = new();

    public static bool Picked => Id.Value.Length > 0;

    public static bool Wears(Row row) => Picked && row.Crew == Crew.Value && row.Id == Id.Value;

    public static void Wear(Row row)
    {
        Crew.Value = row.Crew;
        Id.Value = row.Id;
    }

    public static void WearRandom() => Id.Value = "";

    public static string Worn
    {
        get
        {
            if (!Picked)
                return "Random";
            foreach (var row in Rows)
                if (Wears(row))
                    return row.Name;
            return Id.Value;
        }
    }

    // the pools only exist once the world is up
    public static void Scan(ManualLogSource log)
    {
        if (Rows.Count > 0)
            return;
        try
        {
            for (var crew = 0; crew < CrewCount; crew++)
            {
                if (!CharacterCrewPoolRegistry.TryGetPool((GodConstant.Race_Crews)crew, out var pool) || pool == null)
                    continue;
                var entries = pool.entries_;
                if (entries == null)
                    continue;
                for (var i = 0; i < entries.Length; i++)
                {
                    var entry = entries[i];
                    if (entry == null || string.IsNullOrEmpty(entry.Id) || entry.Id.Length > MaxIdLength)
                        continue;
                    var prefab = entry.Prefab;
                    Rows.Add(new Row((byte)crew, entry.Id, Pretty(prefab != null ? prefab.name : entry.Id), CrewName(crew)));
                }
            }
            if (Rows.Count > 0)
                log.LogInfo($"Characters: {Rows.Count} to pick from");
        }
        catch (Exception e)
        {
            Rows.Clear();
            log.LogWarning($"Reading the characters failed: {e.Message}");
        }
    }

    public static byte[] Blob()
    {
        if (!Picked)
            return Array.Empty<byte>();
        var id = Encoding.UTF8.GetBytes(Id.Value);
        var blob = new byte[1 + id.Length];
        blob[0] = (byte)Crew.Value;
        id.CopyTo(blob, 1);
        return blob;
    }

    public static void Read(Remote remote, byte[] blob)
    {
        var id = blob.Length > 1 && blob.Length <= 1 + MaxIdLength && blob[0] < CrewCount ? Encoding.UTF8.GetString(blob, 1, blob.Length - 1) : "";
        if (remote.CharacterId == id && (id.Length == 0 || remote.CharacterCrew == blob[0]))
            return;
        remote.CharacterCrew = id.Length > 0 ? blob[0] : (byte)0;
        remote.CharacterId = id;
        remote.CharacterChanged = true;
    }

    // false when this game doesn't have that figure or it's all rented out, the caller falls back to any
    public static bool TryRent(Remote remote, Transform parent, out character_animController figure)
    {
        figure = null;
        if (remote.CharacterId.Length == 0)
            return false;
        var crew = (GodConstant.Race_Crews)remote.CharacterCrew;
        if (!CharacterCrewPoolRegistry.TryGetPool(crew, out var pool) || pool == null)
            return false;
        var entries = pool.entries_;
        if (entries == null)
            return false;
        for (var i = 0; i < entries.Length; i++)
        {
            if (entries[i] == null || entries[i].Id != remote.CharacterId)
                continue;
            return CharacterCrewPoolRegistry.TryGetCharacterAt(crew, i, Vector3.zero, Quaternion.identity, parent, out figure) && figure != null;
        }
        return false;
    }

    private static string CrewName(int crew) => Pretty(((GodConstant.Race_Crews)crew).ToString());

    private static string Pretty(string name)
    {
        if (name.StartsWith(NamePrefix, StringComparison.OrdinalIgnoreCase))
            name = name.Substring(NamePrefix.Length);
        var text = new StringBuilder();
        foreach (var c in name.Replace('_', ' ').Trim())
        {
            if (char.IsUpper(c) && text.Length > 0 && char.IsLower(text[text.Length - 1]))
                text.Append(' ');
            text.Append(char.ToUpperInvariant(c));
        }
        return text.ToString();
    }
}
