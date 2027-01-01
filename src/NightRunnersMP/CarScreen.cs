#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using PlanetJem.Input;
using PlanetJem.UI.Hints;
using PlanetJem.UI.Pause;
using Rewired;
using UnityEngine;
using Country = car_carOrigin.CountryOfOrigin;
using Il2CppList = Il2CppSystem.Collections.Generic;

namespace NightRunnersMP;

// CARS in the pause menu: every car in the game, free, with the one you look at next to the list
internal static class CarScreen
{
    private const string Label = "CARS";
    private const float TurnStep = 30f;
    private const float StageSide = 330f;

    private static readonly (string Name, Country[] From)[] Regions =
    {
        ("All", null),
        ("Japan", new[] { Country.japan }),
        ("Europe", new[] { Country.uk, Country.france, Country.italy, Country.germany, Country.sweden, Country.russia }),
        ("USA", new[] { Country.usa }),
    };

    public static CarPicker Picker;
    public static RemoteCars Cars;

    private static ManualLogSource _log;
    // restart race only shows in a race, so its id is free outside one
    private static PauseRestartRaceItem _item;
    private static bool _shown;
    private static Sprite _icon;
    private static PauseUnlocksPage _page;
    private static bool _open;
    private static PageTable _table;
    private static int _tab;
    private static int _focus;
    private static string _shownKey;
    private static List<CarPicker.Row> _rows = new();
    private static readonly HashSet<car_carOrigin.ModelType> Owned = new();
    private static bool _saving;
    private static int _added;
    private static Il2CppSystem.IDisposable _warn;
    private static NavRepeat _sideways;
    private static CarChoice _boxes;
    private static (string Label, bool Auto)[] _choices;
    private static int _choice;
    private static bool _auto;
    // set while the boxes ask where the car goes
    private static List<CarPicker.Place> _places;
    private static float _clickAt;
    // so a double click on a car doesn't add it
    private const float ChoiceClickSeconds = 0.5f;

    public static bool Owns(PauseUnlocksPage page) => _page != null && page.Pointer == _page.Pointer;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        var me = typeof(CarScreen);
        var item = typeof(PauseRestartRaceItem);
        var page = typeof(PauseUnlocksPage);
        harmony.Patch(AccessTools.Method(typeof(PauseHomePage), nameof(PauseHomePage.Enter)), new HarmonyMethod(me, nameof(AddTile)));
        harmony.Patch(AccessTools.Method(item, nameof(PauseRestartRaceItem.IsVisible)), postfix: new HarmonyMethod(me, nameof(Visible)));
        harmony.Patch(AccessTools.Method(item, nameof(PauseRestartRaceItem.Activate)), new HarmonyMethod(me, nameof(Activate)));
        harmony.Patch(AccessTools.Method(typeof(PauseTileView), nameof(PauseTileView.SetContent)), new HarmonyMethod(me, nameof(Tile)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseUnlocksPage.Enter)), new HarmonyMethod(me, nameof(Enter)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseUnlocksPage.Exit)), new HarmonyMethod(me, nameof(Exit)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseUnlocksPage.Tick)), new HarmonyMethod(me, nameof(Tick)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseUnlocksPage.CollectHints)), new HarmonyMethod(me, nameof(CollectHints)));
    }

    public static void Open(PauseController pause)
    {
        if (_page == null)
        {
            var from = pause.home_.UnlocksPage;
            var copy = UnityEngine.Object.Instantiate(from.gameObject, from.transform.parent);
            copy.name = "NRMP cars";
            _page = copy.GetComponent<PauseUnlocksPage>();
            _page.canvas_.gameObject.SetActive(false);
        }
        pause.OpenPage(new IPausePage(_page.Pointer));
    }

    public static string Test(string what)
    {
        var pause = PauseController.Current;
        if (what == "open")
        {
            if (pause == null)
                return PauseController.TryOpen(PauseOpenMode.Menu) ? "menu opened" : "refused";
            Open(pause);
            return _open ? "opened" : "not opened";
        }
        if (!_open)
            return $"cars closed, {Picker?.Status}";
        if (what.StartsWith("row:"))
        {
            StopAsking();
            _focus = int.Parse(what[4..]);
            Draw();
            _table.List.Reveal(_focus);
        }
        else if (what.StartsWith("tab:"))
            Show(int.Parse(what[4..]));
        else if (what == "back")
            _page.pause_.Back();
        else if (what == "go")
            Confirm();
        else if (what is "manual" or "auto" && Focused is { } row)
        {
            _auto = what == "auto";
            AskWhere(row);
        }
        else if (what.StartsWith("step:"))
            Choose(int.Parse(what[5..]));
        else if (what == "ok")
            CloseWarn();
        _shownKey = null;
        return $"{Regions[_tab].Name}, {_rows.Count} rows, at {_focus}, {Picker.Status}, {CarStage.State()}"
            + (_choices == null ? "" : $", choice {_choices[_choice].Label}")
            + (_places == null ? "" : $", choice {_places[_choice].House} of {string.Join(" / ", _places.Select(p => $"{p.Name} {p.Free}/{p.Spots}{(p.Open ? "" : " full")}"))}")
            + (what == "list" ? "\n" + string.Join("\n", _rows.Select((r, i) => $"{i}|{r.FullName}|{r.Name}|{r.Details}{(Owned.Contains(CarKey.Model(r.Model)) ? "|owned" : "")}")) : "");
    }

    private static void AddTile(PauseHomePage __instance)
    {
        try
        {
            var items = __instance.items_;
            _item ??= new PauseRestartRaceItem();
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
            _log.LogError($"Cars page: {e}");
        }
    }

    private static void Visible(PauseRestartRaceItem __instance, GodConstant god, PauseMenuMode mode, ref bool __result)
    {
        if (_item == null || __instance.Pointer != _item.Pointer)
            return;
        __result = _shown = mode == PauseMenuMode.Freeroam || god.scene_currentType == GodConstant.Scene_currentType.MEETSPOT;
    }

    private static void Tile(ref Sprite icon, ref string label)
    {
        var pause = PauseController.Current;
        if (!_shown || icon == null || pause == null || pause.home_ == null || pause.home_.restartRaceIcon_ != icon)
            return;
        if (_icon == null)
            _icon = TileIcon.Draw(
                new (float, float)[] { (4, 20), (4, 32), (8, 36), (18, 38), (26, 48), (44, 48), (52, 38), (60, 34), (60, 20) },
                new (float, float)[] { (23, 38), (28, 44), (34, 44), (34, 38) },
                new (float, float)[] { (37, 38), (37, 44), (42, 44), (47, 38) },
                Wheel(17, 20), Wheel(47, 20));
        icon = _icon;
        label = Label;
    }

    // overlaps are holes, so the top half cuts the arch and the bottom half is the tyre under the car
    private static (float, float)[] Wheel(float x, float y) =>
        Enumerable.Range(0, 12).Select(i => (x + 7f * Mathf.Cos(i * Mathf.PI / 6f), y + 7f * Mathf.Sin(i * Mathf.PI / 6f))).ToArray();

    private static bool Activate(PauseRestartRaceItem __instance, PauseController pause)
    {
        if (_item == null || __instance.Pointer != _item.Pointer)
            return true;
        try
        {
            Open(pause);
        }
        catch (Exception e)
        {
            _log.LogError($"Cars page: {e}");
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
            if (_table == null || Picker == null)
                return false;
            _log.LogInfo("Cars page: enter");
            __instance.pause_ = pause;
            __instance.canvas_.gameObject.SetActive(false);
            _table.Show(true);
            _table.CutBar(StageSide);
            _open = true;
            _added = 0;
            Picker.Owned(Owned);
            CarStage.Open(_table, Cars, Picker, _log);
            var at = _focus;
            Show(_tab);
            _focus = at;
            Draw();
            _table.List.Reveal(_focus);
            __result = true;
        }
        catch (Exception e)
        {
            _log.LogError($"Cars page: {e}");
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
            _log.LogInfo("Cars page: exit");
            CloseWarn();
            StopAsking();
            CarStage.Close();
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
            if (_saving && !Picker.Busy)
            {
                Picker.Owned(Owned);
                Tell(Picker.Status);
            }
            _saving = Picker.Busy;
            if (_warn != null)
            {
                if (GameInput.Released(InputActionId.NavMouseConfirm))
                    CloseWarn();
                Draw();
                if (Focused is { } asked)
                    CarStage.Show(asked, Line(asked));
                return false;
            }
            var tab = !Asking ? PageTable.TabStep() : 0;
            if (tab != 0)
                Show((_tab + tab + Regions.Length) % Regions.Length);
            var sideways = _sideways;
            var side = PauseNavInput.Horizontal(ref sideways);
            _sideways = sideways;
            if (!Asking)
                CarStage.Turn(-side * TurnStep);
            var repeat = __instance.vertical_;
            var step = PauseNavInput.Vertical(ref repeat);
            __instance.vertical_ = repeat;
            var wheel = GameInput.Axis(InputActionId.NavMouseScroll);
            if (step == 0 && wheel != 0f)
                step = wheel > 0f ? -1 : 1;
            if (_choices != null)
            {
                var keys = ReInput.controllers.Keyboard;
                if (side == 0)
                    side = keys.GetKeyDown(KeyCode.D) ? 1 : keys.GetKeyDown(KeyCode.A) ? -1 : step;
                Choose(side);
            }
            else if (_places != null)
            {
                var keys = ReInput.controllers.Keyboard;
                if (step == 0)
                    step = keys.GetKeyDown(KeyCode.S) ? 1 : keys.GetKeyDown(KeyCode.W) ? -1 : 0;
                Choose(step);
            }
            else
                _focus += step;
            Draw();
            if (step != 0 && !Asking)
                _table.List.Reveal(_focus);
            if (GameInput.Released(InputActionId.NavMouseConfirm) && Time.unscaledTime >= _clickAt)
                Confirm();
            if (Focused is { } row)
                CarStage.Show(row, Line(row));
        }
        catch (Exception e)
        {
            _log.LogError($"Cars page: {e}");
        }
        return false;
    }

    private static bool Asking => _choices != null || _places != null;

    private static CarPicker.Row Focused => _focus < _rows.Count ? _rows[_focus] : null;

    private static string Line(CarPicker.Row row) =>
        Picker.Busy || row.Model == _added && !Asking ? Picker.Status
        : Owned.Contains(CarKey.Model(row.Model)) ? "You already have one"
        : "Pick a car to add it to your garage";

    private static void Show(int tab)
    {
        _tab = tab;
        var from = Regions[tab].From;
        _rows = Picker.Rows.Where(r => from == null || from.Contains(r.Country)).OrderBy(r => r.FullName, StringComparer.OrdinalIgnoreCase).ToList();
        _focus = 0;
        _shownKey = null;
        Draw();
        _table.List.Reveal(_focus);
    }

    private static void Confirm()
    {
        if (Picker.Busy || _warn != null)
            return;
        if (_choices != null)
        {
            PlanetJem.UI.UISounds.PlayConfirm(true);
            _log.LogInfo($"Cars page: {_choices[_choice].Label}");
            _auto = _choices[_choice].Auto;
            if (Focused is { } picked)
                AskWhere(picked);
        }
        else if (_places != null)
        {
            PlanetJem.UI.UISounds.PlayConfirm(true);
            var to = _places[_choice];
            _log.LogInfo($"Cars page: to {to.House}");
            if (Focused is { } picked)
                Add(picked, to.House);
        }
        else if (Focused is { } row)
        {
            PlanetJem.UI.UISounds.PlayConfirm(true);
            Ask(row);
        }
    }

    private static void Choose(int step)
    {
        if (step != 0 && _places != null)
        {
            var next = _choice + step;
            while (next >= 0 && next < _places.Count && !_places[next].Open)
                next += step;
            if (next >= 0 && next < _places.Count)
                _choice = next;
        }
        else if (_choices != null)
            _choice = Mathf.Clamp(_choice + step, 0, _choices.Length - 1);
        _boxes.Select(_choice);
    }

    private static void AskWhere(CarPicker.Row row)
    {
        StopAsking();
        var places = CarPicker.Places();
        if (places.Count < 2)
        {
            Add(row, homegarageSpot.HouseSaveID._CAR_STORAGE);
            return;
        }
        _places = places;
        _choice = places.FindIndex(p => p.Open);
        _boxes = new CarChoice(_table, $"Where does the {row.FullName} go?", $"{CarPicker.Gearbox(_auto)[..1].ToUpperInvariant()}{CarPicker.Gearbox(_auto)[1..]}",
            places.Select(p => new CarChoice.Option(p.Name, p.Spots == 0 ? "Always room" : p.Open ? $"{p.Free} of {p.Spots} free" : "Full", p.Open)).ToArray());
        _boxes.Select(_choice);
        _clickAt = Time.unscaledTime + ChoiceClickSeconds;
    }

    private static void Ask(CarPicker.Row row)
    {
        var both = row.HasManual && row.HasAuto;
        _choices = both ? new[] { ("Manual", false), ("Automatic", true) }
            : new[] { row.HasAuto ? ("Automatic", true) : ("Manual", false) };
        _choice = 0;
        var note = both ? "Manual or automatic?" : $"It only comes as {(row.HasAuto ? "an automatic" : "a manual")}.";
        if (Owned.Contains(CarKey.Model(row.Model)))
            note = "You already have one. " + note;
        _boxes = new CarChoice(_table, $"Add the {row.FullName}?", note, _choices.Select(c => new CarChoice.Option(c.Label)).ToArray());
        _boxes.Select(0);
        _clickAt = Time.unscaledTime + ChoiceClickSeconds;
    }

    private static void StopAsking()
    {
        _boxes?.Close();
        _boxes = null;
        _choices = null;
        _places = null;
    }

    private static void Add(CarPicker.Row row, homegarageSpot.HouseSaveID to)
    {
        StopAsking();
        Picker.Auto = _auto;
        _added = row.Model;
        Picker.Pick(row, NetBehaviour.LocalCar, CarStage.Take(row.Model), to);
        _saving = Picker.Busy;
        if (!_saving)
            Tell(Picker.Status);
    }

    private static void Tell(string text)
    {
        CloseWarn();
        _log.LogInfo($"Cars page: \"{text}\"");
        _warn = UIHints.OpenWarn(text, true, false, OnlineScreen.Pack(OnlineScreen.Hint("OK", InputActionId.NavConfirm, CloseWarn)));
    }

    private static void CloseWarn()
    {
        _warn?.Dispose();
        _warn = null;
    }

    private static void Draw()
    {
        _focus = Mathf.Clamp(_focus, 0, Math.Max(0, _rows.Count - 1));
        var key = $"{_tab}\t{_focus}\t{_rows.Count}\t{Owned.Count}";
        if (key == _shownKey)
            return;
        _shownKey = key;
        _page.pause_.Shell?.lcd_?.SetTitle(Label);
        _table.Tabs(Regions.Select(r => r.Name).ToArray(), _tab);
        _table.Columns("CAR", null, null, "");
        _table.Rows(_rows.Count, "No cars here");
        for (var i = 0; i < _rows.Count; i++)
        {
            var row = _table.List.GetRow(i);
            row.SetText(PageTable.NameCell, _rows[i].FullName);
            row.SetText(PageTable.ValueCell, "");
            row.SetColor(Owned.Contains(CarKey.Model(_rows[i].Model)) ? _table.Mine : _table.Normal);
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
            OnlineScreen.Append(hints, OnlineScreen.Hint(_choices != null ? "Cancel" : "Back", InputActionId.NavCancel, () =>
            {
                if (_places != null && Focused is { } row)
                {
                    StopAsking();
                    Ask(row);
                }
                else if (_choices != null)
                    StopAsking();
                else
                    _page.pause_.Back();
            }));
            if (Focused != null && !Picker.Busy)
                OnlineScreen.Append(hints, OnlineScreen.Hint(Asking ? "Select" : "Add", InputActionId.NavConfirm, Confirm));
            if (!Asking)
                OnlineScreen.Append(hints, _table.TabHint());
        }
        catch (Exception e)
        {
            _log.LogError($"Cars page: {e}");
        }
        return false;
    }
}
#endif
