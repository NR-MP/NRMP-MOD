#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Runtime;
using NightRunnersMP.Shared;
using PlanetJem.Input;
using PlanetJem.Races;
using PlanetJem.UI.Hints;
using PlanetJem.UI.Pause;
using UnityEngine;
using Il2CppList = Il2CppSystem.Collections.Generic;

namespace NightRunnersMP;

// the game's UNLOCKS CREW REP page in the pause menu, as the server's LEADERBOARDS while in a room.
// offline the game's page runs untouched
internal static class BoardScreen
{
    private enum Tab { Rank, Wins, Streak, Earnings, Routes, Trials, Drift }

    private sealed class Row
    {
        public string Rank = "";
        public string Name = "";
        public string Rep = "";
        public string Place = "";
        public string Value = "";
        public bool Mine;
        public bool Note;
    }

    private const float AskGapSeconds = 15f;
    private static readonly RaceId[] Races =
    {
        RaceId.MH_SprintFullUphill, RaceId.MH_SprintFullDownhill, RaceId.MH_SprintTakaneUphill, RaceId.MH_SprintTakaneDownhill, RaceId.MH_DragUphill, RaceId.MH_DragYaseonePass,
        RaceId.MH_BattleFullUphill, RaceId.MH_BattleFullDownhill, RaceId.MH_BattleForestParkDownhill, RaceId.MH_BattleTakaneUphill,
    };
    private static readonly meetspot_challenge.MeetspotChallenge_saveID[] Trials =
    {
        meetspot_challenge.MeetspotChallenge_saveID.MH_abandonedHouseUphill_TIME_TRIAL, meetspot_challenge.MeetspotChallenge_saveID.MH_switchbackUphill_TIME_TRIAL,
        meetspot_challenge.MeetspotChallenge_saveID.MH_forestParkDownhill_TIME_TRIAL, meetspot_challenge.MeetspotChallenge_saveID.MH_yaseoneDownhill_TIME_TRIAL,
        meetspot_challenge.MeetspotChallenge_saveID.KIBA_TIME_TRIAL, meetspot_challenge.MeetspotChallenge_saveID.EDAGAWA_TIME_TRIAL, meetspot_challenge.MeetspotChallenge_saveID.TATSUMI_TIME_TRIAL,
        meetspot_challenge.MeetspotChallenge_saveID.SHINSUNA_TIME_TRIAL, meetspot_challenge.MeetspotChallenge_saveID.ARIAKE_TIME_TRIAL,
    };

    private static readonly string[] DriftLists = { "HARUNA, THIS ROOM", "HARUNA, ALL TIME", "EBISU, THIS ROOM", "EBISU, ALL TIME" };

    private static ManualLogSource _log;
    private static PauseUnlocksPage _page;
    private static PageTable _table;
    private static Tab _tab;
    private static readonly int[] Picked = new int[3];
    private static int _focus;
    private static string _shownKey;
    private static NavRepeat _sideways;
    private static readonly Dictionary<int, float> Asked = new();

    private static Online Rooms => OnlineScreen.Hooks?.Rooms;

    private static bool Live => GameTrials.Live;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        var page = typeof(PauseUnlocksPage);
        var me = typeof(BoardScreen);
        harmony.Patch(AccessTools.Method(page, nameof(PauseUnlocksPage.Enter)), new HarmonyMethod(me, nameof(Enter)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseUnlocksPage.Exit)), new HarmonyMethod(me, nameof(Exit)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseUnlocksPage.Tick)), new HarmonyMethod(me, nameof(Tick)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseUnlocksPage.CollectHints)), new HarmonyMethod(me, nameof(CollectHints)));
        harmony.Patch(AccessTools.Method(typeof(PauseTileView), nameof(PauseTileView.SetContent)), new HarmonyMethod(me, nameof(Tile)));
    }

    public static string Test(string what)
    {
        if (what == "open")
        {
            var pause = PauseController.Current;
            if (pause == null)
                return PauseController.TryOpen(PauseOpenMode.Menu) ? "menu opened" : "refused";
            pause.OpenPage(new IPausePage(pause.home_.UnlocksPage.Pointer));
            return "opened";
        }
        if (_page == null)
            return "leaderboards page closed";
        if (what.StartsWith("side:") && Lists > 0)
        {
            Picked[Kind] = (Pick + int.Parse(what.Substring(5)) + Lists) % Lists;
            _shownKey = null;
            return "moved";
        }
        var rows = Rows();
        var tabs = string.Join("  ", Tabs().Select(t => t == _tab ? $"[{Name(t)}]" : Name(t)));
        return $"{Title()} | {tabs}, hints {HintLabels}\n{string.Join("\n", rows.Select((r, i) => $"{(i == _focus ? "*" : " ")}{r.Rank}|{r.Name}|{r.Rep}|{r.Place}|{r.Value}{(r.Mine ? "|mine" : "")}"))}";
    }

    public static string HintLabels { get; private set; } = "";

    private static void Tile(Sprite icon, ref string label)
    {
        if (!Live || icon == null)
            return;
        var pause = PauseController.Current;
        if (pause != null && pause.home_ != null && pause.home_.unlocksIcon_ == icon)
            label = "LEADERBOARDS";
    }

    private static bool Enter(PauseUnlocksPage __instance, PauseController pause, ref bool __result)
    {
        if (!Live || MapScreen.Owns(__instance) || WardrobeScreen.Owns(__instance) || CarScreen.Owns(__instance))
            return true;
        __result = false;
        try
        {
            _log.LogInfo("Leaderboards page: enter");
            _table = PageTable.For(pause, _log);
            if (_table == null)
                return true;
            _page = __instance;
            __instance.pause_ = pause;
            __instance.canvas_.gameObject.SetActive(false);
            _table.Show(true);
            _shownKey = null;
            _focus = 0;
            Asked.Clear();
            Draw();
            __result = true;
        }
        catch (Exception e)
        {
            _log.LogError($"Leaderboards page: {e}");
        }
        return false;
    }

    private static bool Exit(PauseUnlocksPage __instance)
    {
        if (_page == null)
            return true;
        _log.LogInfo("Leaderboards page: exit");
        _page = null;
        try
        {
            _table?.Show(false);
        }
        catch (Exception e)
        {
            _log.LogError($"Leaderboards page: {e}");
        }
        return false;
    }

    private static bool Tick(PauseUnlocksPage __instance)
    {
        if (_page == null)
            return true;
        try
        {
            if (!Live)
            {
                _log.LogInfo("Leaderboards page: off the server, back to the menu");
                __instance.pause_.Back();
                return false;
            }
            var turn = PageTable.TabStep();
            if (turn != 0)
            {
                var tabs = Tabs();
                Show(tabs[(Math.Max(0, tabs.IndexOf(_tab)) + turn + tabs.Count) % tabs.Count]);
                _log.LogInfo($"Leaderboards page: {Name(_tab)}");
            }
            Ask();
            if (Lists > 0)
            {
                var side = PauseNavInput.Horizontal(ref _sideways);
                if (side != 0)
                {
                    Picked[Kind] = (Pick + side + Lists) % Lists;
                    _focus = 0;
                    _shownKey = null;
                    Ask();
                }
            }
            Draw();
            var count = Rows().Count;
            var repeat = __instance.vertical_;
            var step = PauseNavInput.Vertical(ref repeat);
            __instance.vertical_ = repeat;
            var next = Mathf.Clamp(_focus + step, 0, Math.Max(0, count - 1));
            if (next == _focus)
                return false;
            _focus = next;
            _shownKey = null;
            Draw();
            _table.List.Reveal(_focus);
        }
        catch (Exception e)
        {
            _log.LogError($"Leaderboards page: {e}");
        }
        return false;
    }

    private static int Lists => _tab switch { Tab.Routes => Races.Length, Tab.Trials => Trials.Length, Tab.Drift => DriftLists.Length, _ => 0 };

    private static int Kind => _tab switch { Tab.Routes => 0, Tab.Trials => 1, _ => 2 };

    private static int Pick => Picked[Kind];

    private static int Route => _tab == Tab.Routes ? (int)Races[Pick] : (int)Trials[Pick];

    // boards are asked for when looked at and again when they got old
    private static void Ask()
    {
        var key = _tab == Tab.Drift ? -100 - Pick : Lists > 0 ? Route : -1 - (int)_tab;
        if (Asked.TryGetValue(key, out var at) && Time.unscaledTime - at < AskGapSeconds)
            return;
        Asked[key] = Time.unscaledTime;
        if (_tab == Tab.Drift)
            Rooms.WantDrifts((DriftBoard)Pick);
        else if (Lists > 0)
            Rooms.SendTrial(Route, 0);
        else if (_tab == Tab.Rank)
            Rooms.WantBoard();
        else
            Rooms.WantStats((StatBoard)(_tab - Tab.Wins));
    }

    private static List<Tab> Tabs()
    {
        var tabs = Rooms.Stats.Count > 0
            ? new List<Tab> { Tab.Rank, Tab.Wins, Tab.Streak, Tab.Earnings, Tab.Routes, Tab.Trials }
            : new List<Tab> { Tab.Rank, Tab.Routes, Tab.Trials };
        if (Rooms.Drifts.Count > 0)
            tabs.Add(Tab.Drift);
        return tabs;
    }

    private static string Name(Tab tab) => tab switch
    {
        Tab.Wins => "Wins",
        Tab.Streak => "Streak",
        Tab.Earnings => "Earnings",
        Tab.Routes => "Routes",
        Tab.Trials => "Time trials",
        Tab.Drift => "Drift",
        _ => "Rank",
    };

    private static (string Name, string Rep, string Place, string Value) Heads() => _tab switch
    {
        Tab.Rank => ("PLAYER", "REP", "RECORD", "PRESTIGE"),
        Tab.Wins => ("PLAYER", null, null, "WINS / RACES"),
        Tab.Streak => ("PLAYER", null, null, "WINS IN A ROW"),
        Tab.Earnings => ("PLAYER", null, null, "WON"),
        Tab.Drift => ("PLAYER", null, null, "BEST DRIFT"),
        _ => ("PLAYER", null, null, "TIME"),
    };

    public static string Words(string name) => name.Replace("MH_", "").Replace("_TIME_TRIAL", "").Replace('_', ' ').Aggregate("", (text, c) => text.Length > 0 && char.IsUpper(c) && char.IsLower(text[^1]) ? text + " " + c : text + c).ToUpperInvariant();

    private static string RouteName(int at) => _tab == Tab.Drift ? DriftLists[at] : _tab == Tab.Routes ? Words(Races[at].ToString()) : PlanetJem.Localization.Locale.GetChallengeSpotName(Trials[at], false).ToUpperInvariant();

    private static string Number(int value) => value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    private static string Clean(string name) => SafeText.Clean(name, Protocol.MaxNameLength);

    private static List<Row> Rows()
    {
        var rows = new List<Row>();
        var rooms = Rooms;
        var me = rooms.Me?.Id;
        if (_tab == Tab.Drift)
        {
            if (!rooms.Drifts.TryGetValue((DriftBoard)Pick, out var drifts))
                return Note(rows, "LOADING");
            foreach (var entry in drifts)
                rows.Add(new Row { Rank = entry.Rank.ToString(), Name = Clean(entry.Name), Value = Number(entry.Value), Mine = entry.Account == me });
            return rows.Count == 0 ? Note(rows, "NO DRIFTS YET", "TURN ON NRMP: DRIFT SCORE IN THE SETTINGS") : rows;
        }
        if (Lists > 0)
        {
            if (!rooms.TrialBoards.TryGetValue(Route, out var board))
                return Note(rows, "LOADING");
            foreach (var entry in board.Top)
                rows.Add(new Row { Rank = entry.Rank.ToString(), Name = Clean(entry.Name), Value = PlanetJem.Multiplayer.NetSystem.FormatTrialTime(entry.Ms), Mine = entry.Account == me });
            if (rows.Count == 0)
                return Note(rows, "NO TIMES YET", _tab == Tab.Routes ? "WIN OR LOSE, A FINISHED RACE COUNTS" : "DRIVE IT TO SET ONE");
            if (board.Mine > 0 && !rows.Exists(r => r.Mine))
                rows.Add(new Row { Rank = "-", Name = "YOU", Value = PlanetJem.Multiplayer.NetSystem.FormatTrialTime(board.Mine), Mine = true });
            return rows;
        }
        if (_tab == Tab.Rank)
        {
            if (rooms.Board == null)
                return Note(rows, "LOADING");
            foreach (var entry in rooms.Board)
                rows.Add(new Row
                {
                    Rank = entry.Rank.ToString(), Name = Clean(entry.Name), Mine = entry.Account == me,
                    Rep = Number(entry.Rep), Place = $"{entry.Wins}W {entry.Losses}L", Value = entry.Prestige > 0 ? $"P{entry.Prestige}" : "-",
                });
            return rows.Count == 0 ? Note(rows, "NOBODY HAS RACED FOR REP HERE YET") : rows;
        }
        var kind = (StatBoard)(_tab - Tab.Wins);
        if (!rooms.Stats.TryGetValue(kind, out var stats))
            return Note(rows, "LOADING");
        foreach (var entry in stats)
            rows.Add(new Row
            {
                Rank = entry.Rank.ToString(), Name = Clean(entry.Name), Mine = entry.Account == me,
                Value = kind switch { StatBoard.Wins => $"{Number(entry.Value)} / {Number(entry.Extra)}", StatBoard.Streak => Number(entry.Value), _ => "$" + Number(entry.Value) },
            });
        return rows.Count == 0 ? Note(rows, "NOBODY HAS RACED HERE YET") : rows;
    }

    private static List<Row> Note(List<Row> rows, string text, string more = "")
    {
        rows.Add(new Row { Name = text, Value = more, Note = true });
        return rows;
    }

    private static string Title() => Lists > 0 ? $"< {RouteName(Pick)} >  {Pick + 1}/{Lists}" : "LEADERBOARDS";

    private static void Draw()
    {
        var tabs = Tabs();
        if (!tabs.Contains(_tab))
            _tab = Tab.Rank;
        var rows = Rows();
        _focus = Mathf.Clamp(_focus, 0, Math.Max(0, rows.Count - 1));
        var title = Title();
        var key = $"{title}\t{_tab}\t{tabs.Count}\t{_focus}\n" + string.Join("\n", rows.Select(r => $"{r.Rank}\t{r.Name}\t{r.Rep}\t{r.Place}\t{r.Value}\t{r.Mine}"));
        if (key == _shownKey)
            return;
        _shownKey = key;
        var shell = _page.pause_.Shell;
        var lcd = shell != null ? shell.lcd_ : null;
        if (lcd != null)
            lcd.SetTitle(title);
        var table = _table;
        table.Tabs(tabs.Select(Name).ToList(), tabs.IndexOf(_tab));
        var heads = Heads();
        table.Columns(heads.Name, heads.Rep, heads.Place, heads.Value);
        if (rows.Count == 1 && rows[0].Note)
        {
            table.Rows(0, rows[0].Value.Length > 0 ? $"{rows[0].Name}. {rows[0].Value}" : rows[0].Name);
            return;
        }
        table.Rows(rows.Count, null);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = table.List.GetRow(i);
            row.SetText(PageTable.NameCell, rows[i].Rank.Length > 0 ? $"{rows[i].Rank}  {rows[i].Name}" : rows[i].Name);
            row.SetText(PageTable.ValueCell, rows[i].Value);
            if (heads.Place != null)
            {
                row.SetText(PageTable.PlaceCell, rows[i].Place);
                row.SetText(PageTable.RepCell, rows[i].Rep);
            }
            row.SetColor(rows[i].Mine ? table.Mine : table.Normal);
            row.SetFocused(i == _focus);
        }
    }

    private static bool CollectHints(Il2CppList.List<UIHintAction> hints, ref bool __result)
    {
        if (_page == null)
            return true;
        __result = true;
        try
        {
            var labels = new List<string>();
            void Add(string label, InputActionId action, Action run)
            {
                Append(hints, Hint(label, action, run));
                labels.Add($"{label} ({action})");
            }
            Add("Back", InputActionId.NavCancel, () => _page.pause_.Back());
            Append(hints, _table.TabHint());
            labels.Add("Tab (NavPrev NavNext)");
            HintLabels = string.Join(", ", labels);
        }
        catch (Exception e)
        {
            _log.LogError($"Leaderboards page: {e}");
        }
        return false;
    }

    private static void Show(Tab tab)
    {
        _tab = tab;
        _focus = 0;
        _shownKey = null;
    }

    private static UIHintAction Hint(string label, InputActionId action, Action run) =>
        new(label, action, (Il2CppSystem.Action)(Action)(() =>
        {
            _log.LogInfo($"Leaderboards page: {label}");
            try
            {
                run();
            }
            catch (Exception e)
            {
                _log.LogError($"Leaderboards page: {e}");
            }
        }), InputTrigger.Pressed);

    // interop hands a struct with references over as a boxed object, a List<T> of it wants the bytes inside
    private static unsafe void Append(Il2CppList.List<UIHintAction> hints, UIHintAction hint)
    {
        var add = IL2CPP.il2cpp_class_get_method_from_name(IL2CPP.il2cpp_object_get_class(hints.Pointer), "Add", 1);
        var arguments = stackalloc void*[1];
        arguments[0] = (void*)IL2CPP.il2cpp_object_unbox(hint.Pointer);
        var error = IntPtr.Zero;
        IL2CPP.il2cpp_runtime_invoke(add, hints.Pointer, arguments, ref error);
        if (error != IntPtr.Zero)
            _log.LogError("Leaderboards page: the hint list refused a hint");
    }
}
#endif
