#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;
using NightRunnersMP.Shared;
using PlanetJem.Input;
using PlanetJem.UI.Hints;
using PlanetJem.UI.Pause;
using UnityEngine;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppList = Il2CppSystem.Collections.Generic;

namespace NightRunnersMP;

// the game's own CREW RANKING page in the pause menu, as the server's CREWS menu while on a server.
// offline the game's page runs untouched
internal static partial class CrewScreen
{
    private enum Tab { Ranking, Mine, Battle, Manage, Join, Create }

    private sealed class Row
    {
        public string Rank = "";
        public string Name = "";
        public string Rep = "";
        public string Place = "";
        public string Value = "";
        public bool Mine;
        public bool Note;
        public Color? Tint;
        public string Do;
        public Action Run;
    }

    public sealed class Host
    {
        public CrewState Crews;
        public CrewBattle Battle;
        public Func<bool> IsWelcomed;
        public Func<bool> HasSteam;
        public Func<List<(byte Slot, string Name)>> Loose;
    }

    private static readonly (string Name, int Rgb)[] Colours =
    {
        ("Red", 0xE53935), ("Orange", 0xFB8C00), ("Yellow", 0xFDD835), ("Green", 0x43A047), ("Cyan", 0x00ACC1),
        ("Blue", 0x1E88E5), ("Purple", 0x8E24AA), ("Pink", 0xEC407A), ("White", 0xFFFFFF),
    };

    public static Host Hooks;
    public static BepInEx.Configuration.ConfigEntry<bool> Enabled;
    private static ManualLogSource _log;
    private static PauseCrewRankingPage _page;
    private static PageTable _table;
    private static Tab _tab;
    private static string _open;
    private static string _newName = "";
    private static int _newColour;
    private static int _wantColour;
    private static int _focus;
    private static BattleStage _stage;
    private static string _shownKey;
    private static Il2CppSystem.IDisposable _warn;
    private static UIWarnText _field;
    private static UIWarnChoice _choice;

    private static bool Live => Enabled.Value && Hooks != null && Hooks.IsWelcomed();

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        var page = typeof(PauseCrewRankingPage);
        harmony.Patch(AccessTools.Method(page, nameof(PauseCrewRankingPage.Enter)), new HarmonyMethod(typeof(CrewScreen), nameof(Enter)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseCrewRankingPage.Exit)), new HarmonyMethod(typeof(CrewScreen), nameof(Exit)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseCrewRankingPage.Tick)), new HarmonyMethod(typeof(CrewScreen), nameof(Tick)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseCrewRankingPage.CollectHints)), new HarmonyMethod(typeof(CrewScreen), nameof(CollectHints)));
        harmony.Patch(AccessTools.Method(typeof(PauseCrewRankingItem), nameof(PauseCrewRankingItem.IsVisible)), postfix: new HarmonyMethod(typeof(CrewScreen), nameof(Shown)));
        harmony.Patch(AccessTools.Method(typeof(PauseTileView), nameof(PauseTileView.SetContent)), new HarmonyMethod(typeof(CrewScreen), nameof(Tile)));
    }

    public static string Test(string what)
    {
        if (what == "open")
        {
            var pause = PauseController.Current;
            if (pause == null)
                return PauseController.TryOpen(PauseOpenMode.Menu) ? "menu opened" : "refused";
            pause.OpenPage(new IPausePage(pause.home_.CrewRankingPage.Pointer));
            return "opened";
        }
        if (what == "game")
        {
            Enabled.Value = !Enabled.Value;
            return Enabled.Value ? "the server's crews" : "the game's own page";
        }
        if (what.StartsWith("type:") && _field != null)
        {
            _field.Type(what.Substring(5).Replace('_', ' '));
            return _field.Text;
        }
        if (what.StartsWith("choice:") && _choice != null)
        {
            _choice.Move(int.Parse(what.Substring(7)) - _choice.Index);
            return _choice.Value;
        }
        if (what.StartsWith("pick:") && what.Split(':') is { Length: 3 } pick && int.Parse(pick[1]) < Choices.Count)
        {
            var choice = Choices[int.Parse(pick[1])];
            choice.Move(int.Parse(pick[2]) - choice.Index);
            return choice.Value;
        }
        if (_page == null)
            return "crew page closed";
        var rows = Rows();
        var lines = rows.Select((r, i) => $"{(i == _focus ? "*" : " ")}{r.Rank}|{r.Name}|{r.Value}{(r.Rep.Length > 0 ? $"|{r.Rep}|{r.Place}" : "")}");
        var tabs = string.Join("   ", Tabs().Select(t => t == _tab ? $"[{Name(t).ToUpperInvariant()}]" : Name(t).ToUpperInvariant()));
        return $"{Title()} | {tabs}, dialog {(_warn != null ? "open" : "none")}, hints {HintLabels}\n{string.Join("\n", lines)}";
    }

    public static string HintLabels { get; private set; } = "";

    // the game hides the tile in a room, its ranking is the singleplayer one
    private static void Shown(ref bool __result) => __result |= Live;

    private static void Tile(Sprite icon, ref string label)
    {
        if (!Live || icon == null)
            return;
        var pause = PauseController.Current;
        if (pause != null && pause.home_ != null && pause.home_.crewRankingIcon_ == icon)
            label = "CREWS";
    }

    private static bool Enter(PauseCrewRankingPage __instance, PauseController pause, ref bool __result)
    {
        if (!Live)
            return true;
        __result = false;
        try
        {
            _log.LogInfo("Crew page: enter, the server's crews");
            _table = PageTable.For(pause, _log);
            if (_table == null)
                return true;
            _page = __instance;
            __instance.pause_ = pause;
            __instance.canvas_.gameObject.SetActive(false);
            _table.Show(true);
            _shownKey = null;
            var crews = Hooks.Crews;
            _open = null;
            _tab = crews.Mine == null && crews.Invites.Count > 0 ? Tab.Join : Battles && InBattle ? Tab.Battle : Tab.Ranking;
            _focus = _tab == Tab.Ranking ? Math.Max(0, Listed().IndexOf(crews.Mine)) : _tab == Tab.Battle ? Math.Max(0, Rows().FindIndex(r => r.Run != null)) : 0;
            Draw();
            __result = true;
        }
        catch (Exception e)
        {
            _log.LogError($"Crew page: {e}");
        }
        return false;
    }

    private static bool Exit(PauseCrewRankingPage __instance)
    {
        if (_page == null)
            return true;
        _log.LogInfo("Crew page: exit");
        CloseWarn();
        _page = null;
        try
        {
            _table?.Show(false);
        }
        catch (Exception e)
        {
            _log.LogError($"Crew page: {e}");
        }
        return false;
    }

    private static bool Tick(PauseCrewRankingPage __instance)
    {
        if (_page == null)
            return true;
        try
        {
            if (!Live)
            {
                _log.LogInfo("Crew page: off the server, back to the menu");
                __instance.pause_.Back();
                return false;
            }
            Draw();
            if (_warn != null)
                return false;
            var turn = _open == null ? PageTable.TabStep() : 0;
            if (turn != 0)
            {
                var tabs = Tabs();
                Show(tabs[(Math.Max(0, tabs.IndexOf(_tab)) + turn + tabs.Count) % tabs.Count], null, 0);
                _log.LogInfo($"Crew page: {Name(_tab)}");
                Draw();
            }
            var count = Rows().Count;
            if (count == 0)
                return false;
            var repeat = __instance.vertical_;
            var step = PauseNavInput.Vertical(ref repeat);
            __instance.vertical_ = repeat;
            var next = Mathf.Clamp(_focus + step, 0, count - 1);
            if (next == _focus)
                return false;
            _focus = next;
            _shownKey = null;
            Draw();
            _table.List.Reveal(_focus);
        }
        catch (Exception e)
        {
            _log.LogError($"Crew page: {e}");
        }
        return false;
    }

    private static CrewInfo Opened => _open == null ? null : Hooks.Crews.All.Find(c => c.Name == _open);

    // the board: most rep first
    private static List<CrewInfo> Listed() =>
        Hooks.Crews.All.OrderByDescending(c => _byRating && Battles ? Battle.Board.Of(c.Name).Rating : 0).ThenByDescending(c => c.Rep).ThenByDescending(c => c.Members.Count).ThenBy(c => c.Name, StringComparer.Ordinal).ToList();

    private static List<CrewMember> Roster(CrewInfo crew) =>
        crew.Members.Take(1).Concat(crew.Members.Skip(1).OrderByDescending(m => m.Rep)).ToList();

    private static string Rep(int rep) => rep.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " REP";

    private static List<Tab> Tabs() =>
        Hooks.Crews.Mine != null ? Battles ? new List<Tab> { Tab.Ranking, Tab.Mine, Tab.Battle, Tab.Manage } : new List<Tab> { Tab.Ranking, Tab.Mine, Tab.Manage } : new List<Tab> { Tab.Ranking, Tab.Join, Tab.Create };

    private static string Name(Tab tab) => tab switch
    {
        Tab.Mine => "My crew",
        Tab.Battle => Battle?.Now is { Stage: BattleStage.Offered } && Battle.Side == 1 ? "Battle (1)" : "Battle",
        Tab.Manage => "Manage",
        Tab.Join => Hooks.Crews.Invites.Count > 0 ? $"Join ({Hooks.Crews.Invites.Count})" : "Join",
        Tab.Create => "Create",
        _ => "Ranking",
    };

    private static string Number(int value) => value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    private static string Members(CrewInfo crew) => crew.Members.Count == 1 ? "1 MEMBER" : $"{crew.Members.Count} MEMBERS";

    private static (string Name, string Rep, string Place, string Value) Heads()
    {
        var stats = Hooks.Crews.HasStats;
        if (Viewed() != null)
            return stats ? ("MEMBER", "REP", "STATUS", "ROLE") : ("MEMBER", null, null, "ROLE");
        return _tab switch
        {
            Tab.Battle => BattleHeads(),
            Tab.Ranking when _byRating && Battles => ("CREW", "RATING", "BATTLES", "MEMBERS"),
            Tab.Ranking => stats ? ("CREW", "REP", "RECORD", "MEMBERS") : ("CREW", null, null, "MEMBERS"),
            Tab.Join => ("CREW", null, null, "INVITE"),
            _ => ("OPTION", null, null, ""),
        };
    }

    private static CrewInfo Viewed() => _tab == Tab.Mine ? Hooks.Crews.Mine : _tab == Tab.Ranking ? Opened : null;

    private static List<Row> Rows()
    {
        var rows = new List<Row>();
        var crews = Hooks.Crews;
        if (Viewed() is { } crew)
        {
            var roster = Roster(crew);
            var manage = _tab == Tab.Mine && crews.IsLeader;
            for (var i = 0; i < roster.Count; i++)
            {
                var member = roster[i];
                var value = i == 0 ? "LEADER" : "MEMBER";
                var row = new Row { Rank = (i + 1).ToString(), Name = SafeText.Clean(member.Name, Protocol.MaxNameLength), Mine = member.SteamId == crews.Id };
                if (crews.HasStats)
                {
                    row.Rep = Number(member.Rep);
                    row.Place = member.Slot >= 0 ? "ONLINE" : "-";
                    row.Value = member.Prestige > 0 ? $"{value}  P{member.Prestige}" : value;
                }
                else
                    row.Value = member.Slot >= 0 ? value + "   ONLINE" : value;
                if (manage && i > 0)
                {
                    row.Do = "Manage";
                    row.Run = () => AskMember(member);
                }
                rows.Add(row);
            }
            return rows;
        }
        if (_tab is Tab.Join or Tab.Create && !Hooks.HasSteam())
        {
            rows.Add(new Row { Name = "CREWS NEED STEAM", Value = "START STEAM, LOG IN AND JOIN THE SERVER AGAIN", Note = true });
            return rows;
        }
        switch (_tab)
        {
            case Tab.Ranking:
                var listed = Listed();
                for (var i = 0; i < listed.Count; i++)
                {
                    var name = listed[i].Name;
                    if (_byRating && Battles)
                    {
                        var rating = Battle.Board.Of(name);
                        rows.Add(new Row
                        {
                            Rank = (i + 1).ToString(), Name = SafeText.Clean(name, Protocol.MaxCrewLength), Rep = Number(rating.Rating), Place = $"{rating.Wins}W {rating.Losses}L", Value = listed[i].Members.Count.ToString(),
                            Mine = listed[i] == crews.Mine, Tint = crews.ColourOf(name), Do = "Members", Run = () => Open(name),
                        });
                        continue;
                    }
                    rows.Add(new Row
                    {
                        Rank = (i + 1).ToString(), Name = SafeText.Clean(name, Protocol.MaxCrewLength),
                        Rep = crews.HasStats ? Number(listed[i].Rep) : "", Place = crews.HasStats ? $"{listed[i].Wins}W {listed[i].Losses}L" : "",
                        Value = crews.HasStats ? listed[i].Members.Count.ToString() : Members(listed[i]),
                        Mine = listed[i] == crews.Mine, Tint = crews.ColourOf(name), Do = "Members", Run = () => Open(name),
                    });
                }
                break;
            case Tab.Battle:
                BattleRows(rows);
                break;
            case Tab.Join:
                foreach (var invite in crews.Invites)
                {
                    var name = invite.Name;
                    rows.Add(new Row { Name = SafeText.Clean(name, Protocol.MaxCrewLength), Value = "INVITED YOU   " + Members(invite), Tint = crews.ColourOf(name), Do = "Join", Run = () => crews.Accept(name) });
                }
                if (rows.Count == 0)
                    rows.Add(new Row { Name = "NO INVITES", Value = "A CREW'S LEADER INVITES YOU FROM THEIR MANAGE TAB", Note = true });
                break;
            case Tab.Create:
                rows.Add(new Row { Name = "NAME", Value = _newName.Length > 0 ? _newName : "NOT SET", Do = "Change", Run = AskName });
                if (crews.CanColour)
                    rows.Add(new Row { Name = "TAG COLOUR", Value = Colours[_newColour].Name.ToUpperInvariant(), Tint = CrewState.ToColor(Colours[_newColour].Rgb), Do = "Change", Run = AskNewColour });
                rows.Add(new Row { Name = "CREATE THE CREW", Value = _newName.Length >= Protocol.MinCrewLength ? "YOU LEAD IT" : "NEEDS A NAME", Do = "Create", Run = Create });
                break;
            case Tab.Manage:
                if (crews.IsLeader)
                {
                    rows.Add(new Row { Name = "INVITE A PLAYER", Value = "ANYONE HERE WITHOUT A CREW", Do = "Invite", Run = AskInvite });
                    if (crews.CanColour)
                    {
                        var at = Array.FindIndex(Colours, c => c.Rgb == crews.MyColour);
                        rows.Add(new Row { Name = "TAG COLOUR", Value = at < 0 ? "NOT SET" : Colours[at].Name.ToUpperInvariant(), Tint = crews.ColourOf(crews.Mine.Name), Do = "Change", Run = AskColour });
                    }
                    if (crews.HasStats)
                    {
                        rows.Add(new Row { Name = "RENAME", Value = crews.Mine.Name, Do = "Rename", Run = AskRename });
                        rows.Add(new Row { Name = "DISBAND", Value = "EVERY MEMBER IS OUT", Do = "Disband", Run = AskDisband });
                    }
                }
                rows.Add(new Row { Name = "LEAVE THE CREW", Value = crews.Mine.Members.Count == 1 ? "THE CREW GOES WITH YOU" : crews.IsLeader ? "THE NEXT MEMBER LEADS IT" : "", Do = "Leave", Run = AskLeave });
                break;
        }
        return rows;
    }

    private static string Title()
    {
        if (_tab == Tab.Ranking && Opened is { } crew)
            return crew.HasStats ? $"{crew.Name}  #{Listed().IndexOf(crew) + 1}  {Rep(crew.Rep)}" : crew.Name;
        return "CREWS";
    }

    private static void Settle()
    {
        var crews = Hooks.Crews;
        if (_wantColour != 0 && crews.Mine != null)
        {
            if (crews.IsLeader && crews.CanColour)
                crews.SetColour(_wantColour);
            _wantColour = 0;
        }
        if (_open != null && Opened == null)
            Show(Tab.Ranking, null, 0);
        if (!Tabs().Contains(_tab))
            Show(crews.Mine != null ? Tab.Mine : Tab.Ranking, null, 0);
    }

    private static void Draw()
    {
        Settle();
        var rows = Rows();
        var stage = Battle?.Now?.Stage ?? BattleStage.None;
        if (stage != _stage && _tab == Tab.Battle)
            _focus = Math.Max(0, rows.FindIndex(r => r.Run != null));
        _stage = stage;
        _focus = Mathf.Clamp(_focus, 0, Math.Max(0, rows.Count - 1));
        var title = Title();
        var tabs = Tabs();
        var heads = Heads();
        var key = $"{title}\t{_tab}\t{string.Join("|", tabs.Select(Name))}\t{heads}\t{_focus}\n" + string.Join("\n", rows.Select(r => $"{r.Rank}\t{r.Name}\t{r.Rep}\t{r.Place}\t{r.Value}\t{r.Mine}\t{r.Tint}"));
        if (key == _shownKey)
            return;
        _shownKey = key;
        var shell = _page.pause_.Shell;
        var lcd = shell != null ? shell.lcd_ : null;
        if (lcd != null)
            lcd.SetTitle(title);
        var table = _table;
        table.Tabs(tabs.Select(Name).ToList(), tabs.IndexOf(_tab));
        table.Columns(heads.Name, heads.Rep, heads.Place, heads.Value);
        if (rows.Count == 0 || rows.Count == 1 && rows[0].Note)
        {
            table.Rows(0, rows.Count == 0 ? _tab == Tab.Ranking ? Hooks.HasSteam() ? "NO CREWS YET. MAKE ONE ON THE CREATE TAB" : "NO CREWS TO SHOW" : "" : $"{rows[0].Name}. {rows[0].Value}");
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
            if (rows[i].Tint is { } tint)
                row.SetCellColor(PageTable.NameCell, tint);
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
                OnlineScreen.Append(hints, Hint(label, action, run));
                labels.Add($"{label} ({action})");
            }
            var crews = Hooks.Crews;
            var rows = Rows();
            var row = _focus < rows.Count ? rows[_focus] : null;
            var tabs = Tabs();
            var at = tabs.IndexOf(_tab);
            if (_open != null)
                Add("Back", InputActionId.NavCancel, () => Show(Tab.Ranking, null, Math.Max(0, Listed().FindIndex(c => c.Name == _open))));
            else
                Add("Back", InputActionId.NavCancel, () => _page.pause_.Back());
            // the game keeps the hints it collected for a while, so the focused row is looked up on the press
            if (row?.Run != null)
                Add(row.Do, InputActionId.NavConfirm, () => Focused()?.Run?.Invoke());
            if (_tab == Tab.Ranking && _open == null && Battles)
                Add(_byRating ? "By rep" : "By rating", InputActionId.NavActionX, () =>
                {
                    _byRating = !_byRating;
                    _shownKey = null;
                });
            if (_tab == Tab.Join && crews.Invites.Count > 0)
                Add("Decline", InputActionId.NavActionX, () =>
                {
                    if (_tab == Tab.Join && _focus < crews.Invites.Count)
                        crews.Decline(crews.Invites[_focus].Name);
                });
            if (_open == null && at >= 0)
            {
                OnlineScreen.Append(hints, _table.TabHint());
                labels.Add("Tab (NavPrev NavNext)");
            }
            HintLabels = string.Join(", ", labels);
        }
        catch (Exception e)
        {
            _log.LogError($"Crew page: {e}");
        }
        return false;
    }

    private static Row Focused()
    {
        var rows = Rows();
        return _focus < rows.Count ? rows[_focus] : null;
    }

    private static void Open(string crew)
    {
        if (crew == Hooks.Crews.Mine?.Name)
            Show(Tab.Mine, null, 0);
        else
            Show(Tab.Ranking, crew, 0);
    }

    private static void Show(Tab tab, string crew, int focus)
    {
        _tab = tab;
        _open = crew;
        _focus = focus;
        _shownKey = null;
    }

    private static UIHintAction Hint(string label, InputActionId action, Action run) =>
        new(label, action, (Il2CppSystem.Action)(Action)(() =>
        {
            _log.LogInfo($"Crew page: {label}");
            try
            {
                run();
            }
            catch (Exception e)
            {
                _log.LogError($"Crew page: {e}");
            }
        }), InputTrigger.Pressed);

    private static void AskName() => AskText("Crew name", "Name", Protocol.MaxCrewLength, name =>
    {
        if (name.Length > 0)
            _newName = name;
        _shownKey = null;
    });

    private static void AskNewColour() => AskChoice("Tag colour", "Colour", Colours.Select(c => c.Name).ToList(), _newColour, picked =>
    {
        _newColour = picked;
        _shownKey = null;
    });

    private static void Create()
    {
        if (_newName.Length < Protocol.MinCrewLength)
        {
            AskName();
            return;
        }
        Hooks.Crews.Create(_newName);
        _wantColour = Hooks.Crews.CanColour ? Colours[_newColour].Rgb : 0;
        _newName = "";
    }

    private static void AskText(string title, string label, int max, Action<string> done)
    {
        CloseWarn();
        _field = new UIWarnText(label, "", "", (Il2CppSystem.Func<string, string>)(Func<string, string>)(typed => typed.Length > max ? typed.Substring(0, max) : typed));
        var fields = new Il2CppList.List<UIWarnField>();
        fields.Add(_field);
        _warn = UIHints.OpenWarn(title, fields.Cast<Il2CppList.IReadOnlyList<UIWarnField>>(), false, OnlineScreen.Pack(
            Hint("OK", InputActionId.NavConfirm, () =>
            {
                var text = _field?.Text?.Trim() ?? "";
                CloseWarn();
                done(text);
            }),
            Hint("Cancel", InputActionId.NavCancel, CloseWarn)));
    }

    private static void AskLeave()
    {
        var crew = Hooks.Crews.Mine;
        if (crew == null)
            return;
        var last = crew.Members.Count == 1;
        Confirm(last ? $"Leave {crew.Name}? You're the last one, the crew goes with you." : Hooks.Crews.IsLeader ? $"Leave {crew.Name}? {SafeText.Clean(crew.Members[1].Name, Protocol.MaxNameLength)} leads it then." : $"Leave {crew.Name}?",
            "Leave", () =>
            {
                Hooks.Crews.Leave();
                Show(Tab.Ranking, null, 0);
            });
    }

    private static void AskDisband() => Confirm($"Disband {Hooks.Crews.Mine?.Name}? Every member is out and the crew is gone.", "Disband", () =>
    {
        Hooks.Crews.Disband();
        Show(Tab.Ranking, null, 0);
    });

    private static void AskRename() => AskText("Rename the crew", "New name", Protocol.MaxCrewLength, name =>
    {
        if (name.Length >= Protocol.MinCrewLength)
            Hooks.Crews.Rename(name);
    });

    private static void AskMember(CrewMember member)
    {
        var crew = Hooks.Crews.Mine;
        if (crew == null)
            return;
        var name = SafeText.Clean(member.Name, Protocol.MaxNameLength);
        var actions = Hooks.Crews.HasStats ? new List<string> { "Make leader", "Kick" } : new List<string> { "Kick" };
        AskChoice(name, "Do", actions, 0, picked =>
        {
            if (actions[picked] == "Kick")
                Confirm($"Kick {name} from {crew.Name}?", "Kick", () => Hooks.Crews.Kick(member.SteamId));
            else
                Confirm($"Hand {crew.Name} over to {name}? You stay as a member.", "Hand over", () => Hooks.Crews.Promote(member.SteamId));
        });
    }

    private static void AskInvite()
    {
        var loose = Hooks.Loose();
        if (loose.Count == 0)
        {
            Tell("Nobody without a crew is in this room");
            return;
        }
        AskChoice("Invite to the crew", "Player", loose.Select(p => p.Name).ToList(), 0, picked => Hooks.Crews.Invite(loose[picked].Slot));
    }

    private static void AskColour()
    {
        var at = Math.Max(0, Array.FindIndex(Colours, c => c.Rgb == Hooks.Crews.MyColour));
        AskChoice("Tag colour", "Colour", Colours.Select(c => c.Name).ToList(), at, picked => Hooks.Crews.SetColour(Colours[picked].Rgb));
    }

    private static void Confirm(string question, string yes, Action run)
    {
        CloseWarn();
        _warn = UIHints.OpenWarn(question, true, false, OnlineScreen.Pack(
            Hint(yes, InputActionId.NavConfirm, () =>
            {
                CloseWarn();
                run();
            }),
            Hint("Cancel", InputActionId.NavCancel, CloseWarn)));
    }

    private static void Tell(string text)
    {
        CloseWarn();
        _warn = UIHints.OpenWarn(text, true, false, OnlineScreen.Pack(Hint("OK", InputActionId.NavConfirm, CloseWarn)));
    }

    private static void AskChoice(string title, string label, List<string> names, int at, Action<int> done)
    {
        CloseWarn();
        var options = new Il2CppList.List<string>();
        foreach (var name in names)
            options.Add(name);
        var choice = _choice = new UIWarnChoice(label, options.Cast<Il2CppList.IReadOnlyList<string>>(), at, null, true);
        var fields = new Il2CppList.List<UIWarnField>();
        fields.Add(choice);
        _warn = UIHints.OpenWarn(title, fields.Cast<Il2CppList.IReadOnlyList<UIWarnField>>(), false, OnlineScreen.Pack(
            Hint("OK", InputActionId.NavConfirm, () =>
            {
                var picked = Mathf.Clamp(choice.Index, 0, names.Count - 1);
                CloseWarn();
                done(picked);
            }),
            Hint("Cancel", InputActionId.NavCancel, CloseWarn)));
    }

    private static void CloseWarn()
    {
        _warn?.Dispose();
        _warn = null;
        _field = null;
        _choice = null;
        Choices.Clear();
    }
}
#endif
