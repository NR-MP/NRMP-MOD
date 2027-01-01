#if GAME_ONLINE
using System.Collections.Generic;
using System.Linq;
using NightRunnersMP.Shared;
using PlanetJem.Input;
using PlanetJem.Multiplayer;
using PlanetJem.UI.Hints;
using PlanetJem.UI.Pause;
using UnityEngine;

namespace NightRunnersMP;

// a fifth tab on the room's page, after Blocked: the races that are on, confirm on one to watch it
internal static partial class OnlineScreen
{
    private const int RacesCell = 4;
    private const int PlayersTab = 0;
    private const int BlockedTab = 3;
    private const float RacesEvery = 0.5f;

    private static bool _races;
    private static bool _racesLeft;
    private static int _racesFocus;
    private static int _tabBefore;
    private static float _racesDrawn;
    private static List<LiveRace> _racesShown = new();
    private static List<BattleInfo> _battlesShown = new();

    private static CrewBattle Battle => CrewScreen.Hooks?.Battle;

    public static string RacesState => _races ? $"races tab, focus {_racesFocus}: {string.Join("; ", _battlesShown.Select(BattleName).Concat(_racesShown.Select(RaceName)))}" : "races tab closed";

    private static bool RacesOn => _native && Hooks?.Bets != null && Bets.WatchEnabled;

    // false = the game's own tick doesn't run this frame
    private static bool RacesTick(PauseOnlinePage page)
    {
        _racesLeft = false;
        _tabBefore = (int)page.roomTab_;
        if (!_races)
            return true;
        if (!RacesOn || page.view_ != PauseOnlinePage.View.Players)
        {
            _races = false;
            return true;
        }
        if (UIHints.IsWarnActive)
        {
            _racesDrawn = 0f;
            return true;
        }
        // the game steps its four tabs itself, on release: start it one before the tab that comes after mine
        var rig = _testKey;
        var next = GameInput.Released(InputActionId.NavNext);
        if (next || GameInput.Released(InputActionId.NavPrev))
        {
            // a rig key is used up by the first one who asks, the game still has to see this one
            _testKey ??= rig;
            page.roomTab_ = (PauseOnlinePage.InRoomTab)(next ? BlockedTab : PlayersTab);
            return RacesLeave();
        }
        if (PauseNavInput.Back)
            return RacesLeave();
        var count = _battlesShown.Count + _racesShown.Count;
        var move = (GameInput.Pressed(InputActionId.NavDown) ? 1 : 0) - (GameInput.Pressed(InputActionId.NavUp) ? 1 : 0);
        if (move != 0 && count > 0)
        {
            _racesFocus = (_racesFocus + move + count) % count;
            _racesDrawn = 0f;
        }
        if (PauseNavInput.Confirm && Time.unscaledTime >= GamePage.QuietUntil)
            RacesPick();
        if (_page != null && Time.unscaledTime - _racesDrawn >= RacesEvery)
            RacesDraw(page);
        return false;
    }

    private static bool RacesLeave()
    {
        _races = false;
        _racesLeft = true;
        return true;
    }

    private static void RacesAfter(PauseOnlinePage __instance)
    {
        if (_races || !RacesOn || _page == null || __instance.view_ != PauseOnlinePage.View.Players)
            return;
        if (_racesLeft)
        {
            // the game skips its tab strip when it lands on the tab it drew last
            __instance.LayOutTabs(RacesCell + 1, (int)__instance.roomTab_);
            return;
        }
        var now = (int)__instance.roomTab_;
        if (now == _tabBefore)
        {
            RacesLabel(__instance, now);
            return;
        }
        if (_tabBefore == BlockedTab && now == PlayersTab || _tabBefore == PlayersTab && now == BlockedTab)
        {
            _races = true;
            _racesFocus = 0;
            _testKey = null;
            _log.LogInfo("Online page: Races tab");
            RacesDraw(__instance);
        }
        else
            RacesLabel(__instance, now);
    }

    private static void RacesLabel(PauseOnlinePage page, int shown)
    {
        var cell = page.tabs_.GetCell(RacesCell);
        if (cell == null || cell.Text == "Races" && cell.gameObject.activeSelf)
            return;
        page.tabs_.SetText(RacesCell, "Races");
        page.LayOutTabs(RacesCell + 1, shown);
    }

    private static string RaceName(LiveRace race) => $"{Hooks.Bets.Names(race)}{(race.Wager > 0 ? $"  {race.Wager:N0}" : "")}";

    private static string BattleName(BattleInfo battle) => $"{SafeText.Clean(battle.Crews[0], Protocol.MaxCrewLength)}  {battle.Score[0]} - {battle.Score[1]}  {SafeText.Clean(battle.Crews[1], Protocol.MaxCrewLength)}";

    // a battle's own races sit under its one row
    private static bool InBattle(LiveRace race) => _battlesShown.Exists(b => b.Stage == BattleStage.Racing && CrewBattle.Racer(b, race.First) && CrewBattle.Racer(b, race.Second));

    private static void RacesDraw(PauseOnlinePage page)
    {
        _racesDrawn = Time.unscaledTime;
        var bets = Hooks.Bets;
        var me = Hooks.Rooms.Room?.You ?? Protocol.NoSlot;
        var watched = Hooks.Watched();
        _battlesShown = Battle?.Live.ToList() ?? new List<BattleInfo>();
        _racesShown = bets.Live.Where(r => !InBattle(r)).ToList();
        var battles = _battlesShown.Count;
        var count = battles + _racesShown.Count;
        _racesFocus = Mathf.Clamp(_racesFocus, 0, Mathf.Max(0, count - 1));
        page.SetRankShown(false);
        page.tabs_.SetText(RacesCell, "Races");
        page.LayOutTabs(RacesCell + 1, RacesCell);
        page.wideColumns_ = true;
        page.placeColumn_ = false;
        page.ApplyColumns(page.header_);
        page.SetHeader("RACE", "STATUS");
        page.list_.Build(count, false);
        for (var i = 0; i < count; i++)
        {
            if (i < battles)
            {
                var battle = _battlesShown[i];
                page.ApplyColumns(page.list_.GetRow(i));
                page.FillAccountRow(i, BattleName(battle), battle.Stage == BattleStage.LineUp ? "LINE-UPS" : $"{(Battle.Following == battle.Id ? "WATCHING, " : "")}RACE {battle.Race + 1} OF {battle.Size}", false, NetStaff.None);
                page.list_.GetRow(i).SetFocused(i == _racesFocus);
                continue;
            }
            var race = _racesShown[i - battles];
            var open = bets.OpenLeft(race, Time.unscaledTime);
            var state = race.First == watched || race.Second == watched ? "WATCHING"
                : race.First == me || race.Second == me ? "YOUR RACE"
                : open > 0 ? $"BETS OPEN {open} S" : "RACING";
            page.ApplyColumns(page.list_.GetRow(i));
            page.FillAccountRow(i, RaceName(race), state, false, NetStaff.None);
            page.list_.GetRow(i).SetFocused(i == _racesFocus);
        }
        page.SetStatus(count == 0 ? "No races right now" : "");
    }

    private static void RacesPick()
    {
        if (_battlesShown.Count + _racesShown.Count == 0)
            return;
        if (Hooks.Watched() != Protocol.NoSlot || Battle is { Following: not 0 })
        {
            Hooks.StopWatching();
            _racesDrawn = 0f;
            return;
        }
        if (_racesFocus < _battlesShown.Count)
        {
            var no = Battle.Follow(_battlesShown[_racesFocus].Id);
            if (no != null)
                Battle.Tell(no);
            if (no == null && _page != null)
                _page.pause_.Close(true, true);
            return;
        }
        var race = _racesShown[_racesFocus - _battlesShown.Count];
        var me = Hooks.Rooms.Room?.You ?? Protocol.NoSlot;
        if (race.First == me || race.Second == me)
            return;
        Say(Hooks.Watch(race.First));
        if (Hooks.Watching() && _page != null)
            _page.pause_.Close(true, true);
    }
}
#endif
