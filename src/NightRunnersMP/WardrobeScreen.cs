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
using PlanetJem.Walk;
using UnityEngine;
using Il2CppList = Il2CppSystem.Collections.Generic;

namespace NightRunnersMP;

// WARDROBE in the pause menu: who you are on foot and what they wear, with a mirror next to the list
internal static class WardrobeScreen
{
    private sealed class Row
    {
        public string Name = "";
        public bool Worn;
        public AvatarModelId Id;
        public byte[] Outfit;
        public Action Wear;
        public string Value;
        public bool Grey;
    }

    private const string Label = "WARDROBE";
    private const float TurnStep = 30f;
    private const float MirrorSide = 200f;
    // the first list, the body parts themselves
    private const int Overview = -1;

    private static ManualLogSource _log;
    // quit race only shows in a race, so its id is free outside one
    private static PauseQuitRaceItem _item;
    private static bool _shown;
    private static Sprite _icon;
    private static PauseUnlocksPage _page;
    private static bool _open;
    private static PageTable _table;
    private static int _tab;
    private static int _focus;
    private static string _shownKey;
    private static List<Row> _rows = new();
    private static NavRepeat _sideways;
    private const string MixName = "MIX AND MATCH";
    private const string StoryName = "Story character";
    private const string WornAt = "<pos=38%>";
    private static readonly Color Grey = new(0.36f, 0.4f, 0.48f, 1f);

    public static bool Owns(PauseUnlocksPage page) => _page != null && page.Pointer == _page.Pointer;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        var me = typeof(WardrobeScreen);
        var item = typeof(PauseQuitRaceItem);
        var page = typeof(PauseUnlocksPage);
        harmony.Patch(AccessTools.Method(typeof(PauseHomePage), nameof(PauseHomePage.Enter)), new HarmonyMethod(me, nameof(AddTile)));
        harmony.Patch(AccessTools.Method(item, nameof(PauseQuitRaceItem.IsVisible)), postfix: new HarmonyMethod(me, nameof(Visible)));
        harmony.Patch(AccessTools.Method(item, nameof(PauseQuitRaceItem.Activate)), new HarmonyMethod(me, nameof(Activate)));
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
            copy.name = "NRMP wardrobe";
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
            return "wardrobe closed";
        if (what.StartsWith("row:"))
            _focus = int.Parse(what[4..]);
        else if (what.StartsWith("tab:"))
            Show(int.Parse(what[4..]));
        else if (what == "back")
            Back();
        else if (what.StartsWith("turn:"))
            Mirror.Turn(float.Parse(what[5..], System.Globalization.CultureInfo.InvariantCulture));
        else if (what == "go")
            Confirm();
        _rows = Rows();
        _shownKey = null;
        return $"{(_tab == Overview ? "Parts" : Tabs()[_tab])}, {Mirror.State()}\n{string.Join("\n", _rows.Select((r, i) => $"{(i == _focus ? "*" : " ")}{r.Name}{(r.Value != null ? $"|{r.Value}" : "")}{(r.Worn ? "|worn" : "")}{(r.Grey ? "|grey" : "")}"))}";
    }

    private static void AddTile(PauseHomePage __instance)
    {
        try
        {
            var items = __instance.items_;
            _item ??= new PauseQuitRaceItem();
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
            _log.LogError($"Wardrobe page: {e}");
        }
    }

    private static void Visible(PauseQuitRaceItem __instance, GodConstant god, PauseMenuMode mode, ref bool __result)
    {
        if (_item == null || __instance.Pointer != _item.Pointer)
            return;
        __result = _shown = mode == PauseMenuMode.Freeroam || god.scene_currentType == GodConstant.Scene_currentType.MEETSPOT;
    }

    private static void Tile(ref Sprite icon, ref string label)
    {
        var pause = PauseController.Current;
        if (!_shown || icon == null || pause == null || pause.home_ == null || pause.home_.quitRaceIcon_ != icon)
            return;
        if (_icon == null)
            _icon = TileIcon.Draw(new (float, float)[]
            {
                (22, 56), (27, 51), (37, 51), (42, 56), (60, 44), (53, 32), (46, 36), (46, 8), (18, 8), (18, 36), (11, 32), (4, 44),
            });
        icon = _icon;
        label = Label;
    }

    private static bool Activate(PauseQuitRaceItem __instance, PauseController pause)
    {
        if (_item == null || __instance.Pointer != _item.Pointer)
            return true;
        try
        {
            Open(pause);
        }
        catch (Exception e)
        {
            _log.LogError($"Wardrobe page: {e}");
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
            _log.LogInfo("Wardrobe page: enter");
            __instance.pause_ = pause;
            __instance.canvas_.gameObject.SetActive(false);
            if (Wardrobe.On)
                Wardrobe.Preload();
            _table.Show(true);
            _table.CutBar(MirrorSide);
            _open = true;
            _tab = Overview;
            ToWorn();
            Draw();
            _table.List.Reveal(_focus);
            Mirror.Open(_table.Canvas);
            __result = true;
        }
        catch (Exception e)
        {
            _log.LogError($"Wardrobe page: {e}");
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
            _log.LogInfo("Wardrobe page: exit");
            Mirror.Close();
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
            var sideways = _sideways;
            Mirror.Turn(-PauseNavInput.Horizontal(ref sideways) * TurnStep);
            _sideways = sideways;
            var empty = _rows.All(r => r.Wear == null);
            _rows = Rows();
            if (empty && _rows.Any(r => r.Wear != null))
                ToWorn();
            var repeat = __instance.vertical_;
            var step = PauseNavInput.Vertical(ref repeat);
            __instance.vertical_ = repeat;
            var wheel = GameInput.Axis(InputActionId.NavMouseScroll);
            if (step == 0 && wheel != 0f)
                step = wheel > 0f ? -1 : 1;
            var to = _focus + step;
            if (to >= 0 && to < _rows.Count && !_rows[to].Grey)
                _focus = to;
            Draw();
            if (step != 0)
                _table.List.Reveal(_focus);
            if (GameInput.Released(InputActionId.NavMouseConfirm))
                Confirm();
            if (_focus < _rows.Count && _rows[_focus].Wear != null)
                Mirror.Show(_rows[_focus].Id, _rows[_focus].Outfit);
        }
        catch (Exception e)
        {
            _log.LogError($"Wardrobe page: {e}");
        }
        return false;
    }

    private static string[] Tabs() => Wardrobe.On ? Wardrobe.SlotNames.Prepend("Character").ToArray() : new[] { "Character" };

    private static void Show(int tab)
    {
        var from = _tab;
        _tab = tab;
        ToWorn();
        if (tab == Overview)
            _focus = Math.Max(0, from);
        Draw();
        _table.List.Reveal(_focus);
    }

    private static void Back()
    {
        if (_tab == Overview)
            _page.pause_.Back();
        else
            Show(Overview);
    }

    private static void ToWorn()
    {
        _rows = Rows();
        _focus = Math.Max(0, _rows.FindIndex(r => r.Worn));
        _shownKey = null;
    }

    private static List<Row> Rows() => _tab == Overview ? Parts() : _tab == 0 ? Characters() : Pieces(_tab - 1);

    private static List<Row> Parts()
    {
        var self = Current();
        var outfit = Mixed ? Wardrobe.Mine : null;
        // some characters are one piece, there is nothing to swap on them
        var whole = !Mixed && Wardrobe.Ready && Enumerable.Range(0, WardrobeParts.Slots).All(slot => Wardrobe.At(slot, self.Crew, self.Index) < 0);
        var rows = new List<Row>();
        foreach (var name in Tabs())
        {
            var part = rows.Count;
            var row = new Row { Name = name, Id = self, Outfit = outfit, Grey = part > 0 && whole, Wear = () => Show(part) };
            if (part == 0)
                row.Value = Mixed ? MixName : CharacterPick.Picked ? Wardrobe.Characters.FirstOrDefault(c => c.Crew == self.Crew && c.Index == self.Index).Name : StoryName;
            else if (!whole && Wardrobe.Ready)
            {
                var slot = part - 1;
                var at = Mixed ? Wardrobe.At(slot, outfit[slot * 2], outfit[slot * 2 + 1]) : Wardrobe.At(slot, self.Crew, self.Index);
                row.Value = at < 0 ? "" : Wardrobe.Options(slot)[at].Name;
            }
            rows.Add(row);
        }
        return rows;
    }

    private static bool Mixed => Wardrobe.On && Wardrobe.Mine.Length == Wardrobe.Size;

    private static AvatarModelId Current()
    {
        if (CharacterPick.Picked)
            return new AvatarModelId { Crew = (byte)CharacterPick.Crew.Value, Index = (byte)CharacterPick.Index.Value };
        return GamePick();
    }

    // the game only picks once someone is on foot, before that it's the first of the story crew
    private static AvatarModelId GamePick()
    {
        var body = WalkBody.Current;
        if (body != null && body.HasBody && !CharacterPick.Picked)
            return body.ModelId;
        var crew = (byte)WalkBody.CurrentCrew();
        var known = Wardrobe.Characters;
        var at = Math.Max(0, known.ToList().FindIndex(c => c.Crew == crew));
        return new AvatarModelId { Crew = known[at].Crew, Index = known[at].Index };
    }

    private static List<Row> Characters()
    {
        var plain = !Mixed;
        var rows = new List<Row>
        {
            Mix(),
            new() { Name = StoryName, Worn = plain && !CharacterPick.Picked, Id = GamePick(), Wear = () => Become(0, CharacterPick.GamePick, "") },
        };
        foreach (var (crew, index, _, name) in Wardrobe.Characters)
        {
            rows.Add(new Row
            {
                Name = name,
                Worn = plain && CharacterPick.Picked && CharacterPick.Crew.Value == crew && CharacterPick.Index.Value == index,
                Id = new AvatarModelId { Crew = crew, Index = index },
                Wear = () => Become(crew, index, name),
            });
        }
        return rows;
    }

    private static Row Mix()
    {
        var row = new Row { Name = MixName, Worn = Mixed, Id = Current() };
        if (!Wardrobe.On || !Wardrobe.Ready)
            return row;
        var mix = Mixed ? Wardrobe.Mine : Wardrobe.LastMix ?? FirstMix();
        if (mix == null || Wardrobe.Base(mix) is not { } on)
            return row;
        if (!Mixed)
            row.Id = on;
        row.Outfit = mix;
        row.Wear = () =>
        {
            CharacterPick.Set(on.Crew, on.Index, MixName);
            Wardrobe.Wear(mix);
        };
        return row;
    }

    // the clothes of the character on now, or of the first one that can swap them
    private static byte[] FirstMix()
    {
        var self = Current();
        foreach (var (crew, index) in Wardrobe.Characters.Select(c => (c.Crew, c.Index)).Prepend((self.Crew, self.Index)))
        {
            if (Wardrobe.At(WardrobeParts.Slots - 1, crew, index) < 0)
                continue;
            var mix = new byte[Wardrobe.Size];
            for (var slot = 0; slot < WardrobeParts.Slots; slot++)
            {
                var option = Wardrobe.Options(slot)[Math.Max(0, Wardrobe.At(slot, crew, index))];
                mix[slot * 2] = option.Crew;
                mix[slot * 2 + 1] = option.Index;
            }
            return mix;
        }
        return null;
    }

    private static void Become(int crew, int index, string name)
    {
        CharacterPick.Set(crew, index, name);
        if (Mixed)
            Wardrobe.Wear(null);
    }

    private static List<Row> Pieces(int slot)
    {
        if (!Wardrobe.Ready)
        {
            Wardrobe.Preload();
            return new List<Row> { new() { Name = "Loading the clothes" } };
        }
        var self = Current();
        var worn = new byte[Wardrobe.Size];
        for (var i = 0; i < WardrobeParts.Slots; i++)
        {
            var at = Mixed ? Wardrobe.At(i, Wardrobe.Mine[i * 2], Wardrobe.Mine[i * 2 + 1]) : Wardrobe.At(i, self.Crew, self.Index);
            var option = Wardrobe.Options(i)[Math.Max(0, at)];
            worn[i * 2] = option.Crew;
            worn[i * 2 + 1] = option.Index;
        }
        // a character made of one piece has no clothes in the lists
        var now = Mixed ? Wardrobe.At(slot, worn[slot * 2], worn[slot * 2 + 1]) : Wardrobe.At(slot, self.Crew, self.Index);
        var rows = new List<Row>();
        foreach (var option in Wardrobe.Options(slot))
        {
            var outfit = (byte[])worn.Clone();
            outfit[slot * 2] = option.Crew;
            outfit[slot * 2 + 1] = option.Index;
            rows.Add(new Row { Name = option.Name, Worn = rows.Count == now, Id = self, Outfit = outfit, Wear = () => Wardrobe.Wear(outfit) });
        }
        return rows;
    }

    private static void Confirm()
    {
        if (_focus >= _rows.Count || _rows[_focus].Wear == null || _rows[_focus].Worn || _rows[_focus].Grey)
            return;
        PlanetJem.UI.UISounds.PlayConfirm(true);
        if (_tab != Overview)
            _log.LogInfo($"Wardrobe page: {Tabs()[_tab]}, {_rows[_focus].Name}");
        _rows[_focus].Wear();
    }

    private static void Draw()
    {
        _focus = Mathf.Clamp(_focus, 0, Math.Max(0, _rows.Count - 1));
        var key = $"{_tab}\t{_focus}\n" + string.Join("\n", _rows.Select(r => $"{r.Name}\t{r.Worn}\t{r.Value}\t{r.Grey}"));
        if (key == _shownKey)
            return;
        _shownKey = key;
        _page.pause_.Shell?.lcd_?.SetTitle(Label);
        _table.NoTabs();
        if (_tab == Overview)
            _table.Columns($"PART{WornAt}WEARING", null, null, "");
        else
            _table.Columns(Tabs()[_tab].ToUpperInvariant(), null, null, "");
        _table.Rows(_rows.Count, null);
        for (var i = 0; i < _rows.Count; i++)
        {
            var row = _table.List.GetRow(i);
            row.SetText(PageTable.NameCell, string.IsNullOrEmpty(_rows[i].Value) ? _rows[i].Name : $"{_rows[i].Name}{WornAt}{_rows[i].Value}");
            row.SetText(PageTable.ValueCell, "");
            row.SetColor(_rows[i].Grey ? Grey : _rows[i].Worn ? _table.Mine : _table.Normal);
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
            OnlineScreen.Append(hints, OnlineScreen.Hint("Back", InputActionId.NavCancel, Back));
            if (_focus < _rows.Count && _rows[_focus].Wear != null && !_rows[_focus].Worn)
                OnlineScreen.Append(hints, OnlineScreen.Hint(_tab == Overview ? "Open" : "Wear", InputActionId.NavConfirm, Confirm));
        }
        catch (Exception e)
        {
            _log.LogError($"Wardrobe page: {e}");
        }
        return false;
    }
}
#endif
