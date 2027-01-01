#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using PlanetJem.Input;
using PlanetJem.UI.Hints;
using PlanetJem.UI.Pause;
using UnityEngine;
using Il2CppList = Il2CppSystem.Collections.Generic;

namespace NightRunnersMP;

// CUSTOM MAPS in the pause menu: a tile of its own and a page for the custom maps, with or without a server
internal static class MapScreen
{
    public sealed class Host
    {
        public Maps Maps;
        public Teleports Teleports;
        public Func<IEnumerable<Remote>> Others;
        public Func<Remote, Teleports.Place> ToPlayer;
        public Func<string> Blocked;
    }

    private sealed class Row
    {
        public string Name = "";
        public string Author = "";
        public string Converter = "";
        public string Value = "";
        public bool Here;
        public string Confirm;
        public Action Run;
    }

    public const string Path = "ESC, CUSTOM MAPS";
    private const string Label = "CUSTOM MAPS";

    public static Host Hooks;
    private static ConfigEntry<bool> _enabled;
    private static ManualLogSource _log;
    // the game keeps its menu items by id, quit event never shows in freeroam so its id is free there
    private static PauseQuitEventItem _item;
    private static bool _quitShown;
    private static PauseUnlocksPage _page;
    private static bool _open;
    private static PageTable _table;
    private static bool _spots;
    private static int _focus;
    private static string _shownKey;
    private static List<Row> _rows = new();
    private static Action _then;
    private static Sprite _icon;

    private static readonly (float, float)[] Sheet = { (4, 34), (22, 40), (22, 14), (42, 6), (60, 12), (60, 40), (50, 37), (46, 30), (42, 32), (42, 6), (22, 14), (4, 8) };
    private static readonly (float, float)[] Fold = { (22, 14), (24, 13), (24, 34), (22, 34) };
    private static readonly (float, float)[] Pin = { (34, 22), (45, 42), (47, 49), (44, 56), (38, 60), (30, 60), (24, 56), (21, 49), (23, 42) };
    private static readonly (float, float)[] Hole = { (34, 44), (38, 46), (40, 50), (38, 54), (34, 56), (30, 54), (28, 50), (30, 46) };

    private static bool On => _enabled.Value && Hooks != null;

    public static bool Owns(PauseUnlocksPage page) => _page != null && page.Pointer == _page.Pointer;

    public static void Install(Harmony harmony, ConfigFile config, ManualLogSource log)
    {
        _log = log;
        _enabled = config.Bind("Maps", "Enabled", true, "CUSTOM MAPS in the pause menu, for the custom maps in the game's Maps folder.");
        var me = typeof(MapScreen);
        var item = typeof(PauseQuitEventItem);
        var page = typeof(PauseUnlocksPage);
        harmony.Patch(AccessTools.Method(typeof(PauseHomePage), nameof(PauseHomePage.Enter)), new HarmonyMethod(me, nameof(AddTile)));
        harmony.Patch(AccessTools.Method(item, nameof(PauseQuitEventItem.IsVisible)), postfix: new HarmonyMethod(me, nameof(Visible)));
        harmony.Patch(AccessTools.Method(item, nameof(PauseQuitEventItem.Activate)), new HarmonyMethod(me, nameof(Activate)));
        harmony.Patch(AccessTools.Method(typeof(PauseTileView), nameof(PauseTileView.SetContent)), new HarmonyMethod(me, nameof(Tile)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseUnlocksPage.Enter)), new HarmonyMethod(me, nameof(Enter)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseUnlocksPage.Exit)), new HarmonyMethod(me, nameof(Exit)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseUnlocksPage.Tick)), new HarmonyMethod(me, nameof(Tick)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseUnlocksPage.CollectHints)), new HarmonyMethod(me, nameof(CollectHints)));
    }

    // picks run once the menu is gone, the game is paused until then
    public static void Update()
    {
        if (_then == null || PauseController.IsOpen)
            return;
        var run = _then;
        _then = null;
        run();
    }

    public static string Test(string what)
    {
        var pause = PauseController.Current;
        if (what == "open")
        {
            if (pause == null)
                return PauseController.TryOpen(PauseOpenMode.Menu) ? "menu opened" : "refused";
            _item.Activate(pause.home_, pause);
            return _open ? "opened" : "not opened";
        }
        if (!_open)
            return "maps page closed";
        if (what.StartsWith("row:"))
        {
            _focus = int.Parse(what.Substring(4));
            _shownKey = null;
            return "moved";
        }
        if (what == "tab")
            Turn();
        if (what == "go")
            Confirm();
        return $"{Title()}\n{string.Join("\n", _rows.Select((r, i) => $"{(i == _focus ? "*" : " ")}{r.Name}|{r.Author}|{r.Converter}|{r.Value}|{r.Confirm}{(r.Here ? "|here" : "")}"))}";
    }

    private static void AddTile(PauseHomePage __instance)
    {
        if (!On)
            return;
        try
        {
            var items = __instance.items_;
            _item ??= new PauseQuitEventItem();
            if (items.Any(i => i.Pointer == _item.Pointer))
                return;
            var more = new Il2CppReferenceArray<PauseMenuItem>(items.Length + 1);
            var at = 0;
            foreach (var item in items)
            {
                if (item.Id == PauseMenuItemId.QuitGame)
                    more[at++] = _item;
                more[at++] = item;
            }
            if (at == items.Length)
                more[at] = _item;
            __instance.items_ = more;
        }
        catch (Exception e)
        {
            _log.LogError($"Maps page: {e}");
        }
    }

    private static void Visible(PauseQuitEventItem __instance, GodConstant god, PauseMenuMode mode, ref bool __result)
    {
        if (_item == null || __instance.Pointer != _item.Pointer)
        {
            if (__instance.Id == PauseMenuItemId.QuitEvent)
                _quitShown = __result;
            return;
        }
        __result = On && !_quitShown && (mode == PauseMenuMode.Freeroam || god.scene_currentType == GodConstant.Scene_currentType.MEETSPOT);
    }

    private static void Tile(ref Sprite icon, ref string label)
    {
        var pause = PauseController.Current;
        if (_quitShown || _item == null || icon == null || pause == null || pause.home_ == null || pause.home_.quitEventIcon_ != icon)
            return;
        if (_icon == null)
            _icon = TileIcon.Draw(Sheet, Fold, Pin, Hole);
        icon = _icon;
        label = Label;
    }

    private static bool Activate(PauseQuitEventItem __instance, PauseController pause)
    {
        if (_item == null || __instance.Pointer != _item.Pointer)
            return true;
        try
        {
            if (_page == null)
            {
                var from = pause.home_.UnlocksPage;
                var copy = UnityEngine.Object.Instantiate(from.gameObject, from.transform.parent);
                copy.name = "NRMP maps";
                _page = copy.GetComponent<PauseUnlocksPage>();
                _page.canvas_.gameObject.SetActive(false);
            }
            pause.OpenPage(new IPausePage(_page.Pointer));
        }
        catch (Exception e)
        {
            _log.LogError($"Maps page: {e}");
        }
        return false;
    }

    private static bool Enter(PauseUnlocksPage __instance, PauseController pause, ref bool __result)
    {
        if (!Owns(__instance))
            return true;
        __result = false;
        try
        {
            _table = PageTable.For(pause, _log);
            if (_table == null)
                return false;
            _log.LogInfo("Maps page: enter");
            __instance.pause_ = pause;
            __instance.canvas_.gameObject.SetActive(false);
            Hooks.Maps.Scan();
            _table.Show(true);
            _open = true;
            _spots = false;
            _shownKey = null;
            _rows = Rows();
            _focus = Math.Max(0, _rows.FindIndex(r => r.Here));
            Draw();
            __result = true;
        }
        catch (Exception e)
        {
            _log.LogError($"Maps page: {e}");
        }
        return false;
    }

    private static bool Exit(PauseUnlocksPage __instance)
    {
        if (!Owns(__instance))
            return true;
        if (_open)
        {
            _open = false;
            _log.LogInfo("Maps page: exit");
            _table?.Show(false);
        }
        return false;
    }

    private static bool Tick(PauseUnlocksPage __instance)
    {
        if (!Owns(__instance))
            return true;
        if (!_open)
            return false;
        try
        {
            if (PageTable.TabStep() != 0)
                Turn();
            _rows = Rows();
            Draw();
            var repeat = __instance.vertical_;
            var step = PauseNavInput.Vertical(ref repeat);
            __instance.vertical_ = repeat;
            var next = Mathf.Clamp(_focus + step, 0, Math.Max(0, _rows.Count - 1));
            if (next == _focus)
                return false;
            _focus = next;
            Draw();
            _table.List.Reveal(_focus);
        }
        catch (Exception e)
        {
            _log.LogError($"Maps page: {e}");
        }
        return false;
    }

    private static bool OnMap => Hooks.Maps.Current != null;

    private static void Turn()
    {
        if (!OnMap)
            return;
        _spots = !_spots;
        _focus = 0;
        _shownKey = null;
        _rows = Rows();
    }

    private static List<Row> Rows()
    {
        if (!OnMap)
            _spots = false;
        return _spots ? Spots() : MapRows();
    }

    // haruna first, then the installed maps, then maps others are on that can't be joined
    private static List<Row> MapRows()
    {
        var maps = Hooks.Maps;
        var here = maps.Current?.Hash ?? "";
        var others = Hooks.Others().ToList();
        var rows = new List<Row>();
        void Add(string hash, string name, string author, string converter, string confirm, Action run)
        {
            var count = others.Count(r => r.MapHash == hash) + (hash == here ? 1 : 0);
            rows.Add(new Row
            {
                Name = name, Author = author, Converter = converter, Value = count > 0 ? count.ToString() : "-",
                Here = hash == here, Confirm = hash == here ? null : confirm, Run = run,
            });
        }
        Add("", "Mount Haruna", "Base game", "", "Travel", () => maps.Leave());
        foreach (var map in maps.Installed)
            Add(map.Hash, map.Name, map.Author, map.Converter, maps.OnPort ? null : "Travel", () => maps.Enter(map));
        if (maps.Installed.Count == 0)
            rows.Add(new Row { Name = "No maps in the Maps folder", Value = "-" });
        foreach (var group in others.Where(r => r.MapHash.Length > 0 && maps.Installed.All(m => m.Hash != r.MapHash)).GroupBy(r => r.MapHash))
        {
            var first = group.First();
            Add(group.Key, first.MapName, maps.Installed.Any(m => m.Id == first.MapId) ? "Other version" : "Not installed", "", null, null);
        }
        rows.Add(new Row { Name = "Minimap and GPS map", Author = "De_Gale" });
        return rows;
    }

    private static List<Row> Spots()
    {
        var hash = Hooks.Maps.Current.Hash;
        var rows = MapPlaces().Select(place => ToRow(place, place.Kind == "START" ? "Start" : "Spot")).ToList();
        foreach (var remote in Hooks.Others().Where(r => !r.IsBot && r.Interp.HasData && r.MapHash == hash).OrderBy(r => r.Id))
            rows.Add(ToRow(Hooks.ToPlayer(remote), "Player"));
        return rows;
    }

    public static List<Teleports.Place> MapPlaces()
    {
        var places = Hooks.Maps.Places();
        if (places.Exists(p => p.Kind == "SPOT" && p.Name == "Start"))
            places.RemoveAll(p => p.Kind == "START");
        return places;
    }

    // picked on the pause map instead of this page
    public static void GoFromMap(Teleports.Place place)
    {
        var pause = PauseController.Current;
        if (pause == null || !PauseController.IsOpen)
            return;
        if (Hooks.Blocked() is { } reason)
        {
            pause.Shell?.lcd_?.SetTitle(reason.ToUpperInvariant());
            return;
        }
        _then = ToRow(place, "").Run;
        pause.Close(true, true);
    }

    private static Row ToRow(Teleports.Place place, string kind) => new()
    {
        Name = place.Name, Value = kind, Confirm = "Teleport",
        Run = () =>
        {
            if (place.Run != null)
                place.Run();
            else
                Hooks.Teleports.Go(place);
        },
    };

    private static void Confirm()
    {
        if (_focus >= _rows.Count || _rows[_focus].Confirm == null)
            return;
        var row = _rows[_focus];
        _log.LogInfo($"Maps page: {row.Confirm}, {row.Name}");
        if (Hooks.Blocked() is { } reason)
        {
            _page.pause_.Shell?.lcd_?.SetTitle(reason.ToUpperInvariant());
            return;
        }
        _then = row.Run;
        _page.pause_.Close(true, true);
    }

    private static string Title() => _spots ? Hooks.Maps.Current.Name.ToUpperInvariant() : Label;

    private static void Draw()
    {
        _focus = Mathf.Clamp(_focus, 0, Math.Max(0, _rows.Count - 1));
        var key = $"{_spots}\t{OnMap}\t{_focus}\n" + string.Join("\n", _rows.Select(r => $"{r.Name}\t{r.Author}\t{r.Converter}\t{r.Value}\t{r.Here}"));
        if (key == _shownKey)
            return;
        _shownKey = key;
        _page.pause_.Shell?.lcd_?.SetTitle(Title());
        _table.Tabs(OnMap ? new[] { "Maps", "Teleport" } : new[] { "Maps" }, _spots ? 1 : 0);
        if (_spots)
            _table.Columns("PLACE", null, null, "");
        else
            _table.Columns("MAP", "AUTHOR", "PORTED BY", "PLAYERS");
        _table.Rows(_rows.Count, null);
        for (var i = 0; i < _rows.Count; i++)
        {
            var row = _table.List.GetRow(i);
            row.SetText(PageTable.NameCell, _rows[i].Name);
            row.SetText(PageTable.ValueCell, _rows[i].Value);
            if (!_spots)
            {
                row.SetText(PageTable.RepCell, _rows[i].Author);
                row.SetText(PageTable.PlaceCell, _rows[i].Converter);
            }
            row.SetColor(_rows[i].Here ? _table.Mine : _table.Normal);
            row.SetFocused(i == _focus);
        }
    }

    private static bool CollectHints(PauseUnlocksPage __instance, Il2CppList.List<UIHintAction> hints, ref bool __result)
    {
        if (!Owns(__instance))
            return true;
        __result = true;
        if (!_open)
            return false;
        try
        {
            OnlineScreen.Append(hints, Hint("Back", InputActionId.NavCancel, () => _page.pause_.Back()));
            if (_focus < _rows.Count && _rows[_focus].Confirm is { } confirm)
                OnlineScreen.Append(hints, Hint(confirm, InputActionId.NavConfirm, Confirm));
            if (OnMap)
                OnlineScreen.Append(hints, _table.TabHint());
        }
        catch (Exception e)
        {
            _log.LogError($"Maps page: {e}");
        }
        return false;
    }

    private static UIHintAction Hint(string label, InputActionId action, Action run) =>
        new(label, action, (Il2CppSystem.Action)(Action)(() =>
        {
            try
            {
                run();
            }
            catch (Exception e)
            {
                _log.LogError($"Maps page: {e}");
            }
        }), InputTrigger.Pressed);
}
#endif
