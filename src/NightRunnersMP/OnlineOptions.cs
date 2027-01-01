#if GAME_ONLINE
using System;
using System.IO;
using System.Linq;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using PlanetJem.GameSettings;
using PlanetJem.UI.GameSettings;
using UnityEngine;

namespace NightRunnersMP;

// the game saves its online options but its load leaves them out, so every start they were back at the game's defaults
internal static class OnlineOptions
{
    private const string KeptFile = "NRMP-options.txt";

    private static readonly string[] Names = { "PlayerNames", "RaceChallenges", "Chat", "OtherLiveries", "ShareLivery", "SyncMusic", "LiveryCache", "DriftScore", "Traffic", "ChatColour" };

    private const SettingId DriftId = (SettingId)9001;
    private const string DriftName = "NRMP: Drift score";
    private const SettingId TrafficId = (SettingId)9002;
    private const string TrafficName = "NRMP: Traffic";
    private const SettingId ColourId = (SettingId)9003;
    private const string ColourName = "NRMP: Chat colour";
    private const string NrmpPrefix = "NRMP: ";

    private static ManualLogSource _log;
    private static ConfigEntry<int>[] _kept;
    private static bool _loaded;
    private static float _lookAt;

    public static void Install(Harmony harmony, ConfigFile config, ManualLogSource log)
    {
        _log = log;
        const string where = "Kept between game starts. Set in the game under Settings.";
        _kept = new[]
        {
            config.Bind("Game options", Names[0], 1, where),
            config.Bind("Game options", Names[1], 1, where),
            config.Bind("Game options", Names[2], 1, where),
            config.Bind("Game options", Names[3], 2, "Other players' liveries: 2 everyone, 1 friends only, 0 nobody. " + where),
            config.Bind("Game options", Names[4], 1, "Others get to see your livery. " + where),
            config.Bind("Game options", Names[5], 1, where),
            config.Bind("Game options", Names[6], 2, where),
            config.Bind("Game options", Names[7], 0, "Points on screen while you drift. " + where),
            config.Bind("Game options", Names[8], Traffic.Off.Value ? 0 : 1, "Traffic on your screen, others keep theirs. " + where),
            config.Bind("Game options", Names[9], 0, "The colour of your name in chat: " + string.Join(", ", ChatBox.Picks.Select((p, i) => $"{i} {p.Name}")) + ". " + where),
        };
        harmony.Patch(AccessTools.Method(typeof(UISettingsCatalog), nameof(UISettingsCatalog.CollectSections)), prefix: new HarmonyMethod(typeof(OnlineOptions), nameof(AddRow)));
        harmony.Patch(AccessTools.Method(typeof(UISettingsCatalog), nameof(UISettingsCatalog.Resolve)), prefix: new HarmonyMethod(typeof(OnlineOptions), nameof(RowName)));
        harmony.Patch(AccessTools.Method(typeof(GameSettingsStore), nameof(GameSettingsStore.Get)), prefix: new HarmonyMethod(typeof(OnlineOptions), nameof(GetRow)));
        harmony.Patch(AccessTools.Method(typeof(GameSettingsStore), nameof(GameSettingsStore.Set)), prefix: new HarmonyMethod(typeof(OnlineOptions), nameof(SetRow)));
        harmony.Patch(AccessTools.Method(typeof(GodConstant), nameof(GodConstant.gameSettings_load)), postfix: new HarmonyMethod(typeof(OnlineOptions), nameof(Loaded)));
    }

    private static void AddRow(SettingsCatalog catalog)
    {
        if (catalog == null || catalog.Domain != SettingsDomain.Game)
            return;
        foreach (var category in catalog.Categories)
        {
            var rows = category.Options.ToList();
            var at = rows.FindIndex(r => r.Id == SettingId.Game_OtherLiveries);
            if (at < 0 || rows.Any(r => r.Id == DriftId))
                continue;
            rows.Insert(at, OnOff(DriftId, DriftName, rows[at].Flags));
            rows.Insert(at + 1, OnOff(TrafficId, TrafficName, rows[at].Flags));
            rows.Insert(at + 2, new SettingOptionDefinition
            {
                id_ = ColourId,
                displayNameId_ = ColourName,
                widget_ = SettingWidgetType.Select,
                max_ = ChatBox.Picks.Length - 1,
                optionLabelIds_ = ChatBox.Picks.Select(p => NrmpPrefix + p.Name).ToArray(),
                flags_ = rows[at].Flags,
            });
            category.options_ = rows.ToArray();
        }
    }

    private static SettingOptionDefinition OnOff(SettingId id, string name, SettingOptionFlags flags) => new()
    {
        id_ = id,
        displayNameId_ = name,
        widget_ = SettingWidgetType.SelectOnOff,
        max_ = 1,
        flags_ = flags,
    };

    private static bool RowName(string key, ref string __result)
    {
        if (key == null || !key.StartsWith(NrmpPrefix, StringComparison.Ordinal))
            return true;
        __result = key is DriftName or TrafficName or ColourName ? key : key.Substring(NrmpPrefix.Length);
        return false;
    }

    private static bool GetRow(SettingId id, ref int __result)
    {
        if (id == DriftId)
            __result = DriftScore.On ? 1 : 0;
        else if (id == TrafficId)
            __result = Traffic.Off.Value ? 0 : 1;
        else if (id == ColourId)
            __result = ChatBox.Picked;
        else
            return true;
        return false;
    }

    private static bool SetRow(SettingId id, int value)
    {
        if (id == DriftId)
            DriftScore.On = value != 0;
        else if (id == TrafficId)
            Traffic.Off.Value = value == 0;
        else if (id == ColourId)
            ChatBox.Picked = PickInRange(value);
        else
            return true;
        return false;
    }

    private static int PickInRange(int value) => value > 0 && value < ChatBox.Picks.Length ? value : 0;

    private static void Loaded(GodConstant __instance)
    {
        var settings = __instance.gameSettings;
        if (settings == null)
            return;
        var had = Read(settings);
        var from = FromSaves() ? "the save folder" : "the config";
        for (var i = 0; i < _kept.Length; i++)
            Write(settings, i, Mathf.Max(0, _kept[i].Value));
        _loaded = true;
        ToSaves();
        _log.LogInfo($"Game options: put back {Line(Read(settings))} from {from}, the game had loaded {string.Join(" ", had)}");
    }

    public static void Tick()
    {
        if (!_loaded || Time.unscaledTime < _lookAt)
            return;
        _lookAt = Time.unscaledTime + 1f;
        var settings = GodConstant.Instance?.gameSettings;
        if (settings == null)
            return;
        var now = Read(settings);
        var changed = false;
        for (var i = 0; i < _kept.Length; i++)
        {
            if (now[i] == _kept[i].Value)
                continue;
            _log.LogInfo($"Game options: {Names[i]} set to {now[i]} in the game, was {_kept[i].Value}, kept for next time");
            _kept[i].Value = now[i];
            changed = true;
        }
        if (changed)
            ToSaves();
    }

    // the config is gone after a fresh install of the game folder, the save folder isn't
    private static bool FromSaves()
    {
        try
        {
            var path = Path.Combine(Application.persistentDataPath, KeptFile);
            if (!File.Exists(path))
                return false;
            foreach (var line in File.ReadAllLines(path))
            {
                var parts = line.Split('=');
                var which = Array.IndexOf(Names, parts[0].Trim());
                if (which >= 0 && parts.Length == 2 && int.TryParse(parts[1], out var value))
                    _kept[which].Value = value;
            }
            return true;
        }
        catch (Exception e)
        {
            _log.LogWarning($"Game options: reading {KeptFile} failed: {e.Message}");
            return false;
        }
    }

    private static void ToSaves()
    {
        try
        {
            File.WriteAllLines(Path.Combine(Application.persistentDataPath, KeptFile), Names.Select((name, i) => $"{name}={_kept[i].Value}"));
        }
        catch (Exception e)
        {
            _log.LogWarning($"Game options: writing {KeptFile} failed: {e.Message}");
        }
    }

    private static string Line(int[] values) => string.Join(", ", values.Select((v, i) => $"{Names[i]} {v}"));

    private static int[] Read(GodConstant.GameSettings s) =>
        new[] { s.game_playerNames, s.game_raceChallenges, s.game_chat, s.game_otherLiveries, s.game_shareLivery, s.game_syncMusic, s.game_liveryCache, DriftScore.On ? 1 : 0, Traffic.Off.Value ? 0 : 1, ChatBox.Picked };

    private static void Write(GodConstant.GameSettings s, int which, int value)
    {
        switch (which)
        {
            case 0: s.game_playerNames = value; break;
            case 1: s.game_raceChallenges = value; break;
            case 2: s.game_chat = value; break;
            case 3: s.game_otherLiveries = value; break;
            case 4: s.game_shareLivery = value; break;
            case 5: s.game_syncMusic = value; break;
            case 6: s.game_liveryCache = value; break;
            case 7: DriftScore.On = value != 0; break;
            case 8: Traffic.Off.Value = value == 0; break;
            case 9: ChatBox.Picked = PickInRange(value); break;
        }
    }
}
#endif
