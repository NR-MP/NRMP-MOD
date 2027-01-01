#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Linq;
using NightRunnersMP.Shared;
using PlanetJem.Input;
using PlanetJem.Races;
using PlanetJem.UI.Hints;
using UnityEngine;
using Il2CppList = Il2CppSystem.Collections.Generic;

namespace NightRunnersMP;

// the BATTLE tab
internal static partial class CrewScreen
{
    private static readonly List<int> Picks = new();
    private static readonly List<UIWarnChoice> Choices = new();
    private static int _pickedFor;
    private static bool _byRating;

    private static CrewBattle Battle => Hooks.Battle;

    private static bool Battles => Battle is { On: true };

    private static bool InBattle => Battle?.Now != null && Battle.Side >= 0;

    private static string Crew(string name) => SafeText.Clean(name, Protocol.MaxCrewLength);

    private static string Bet(int bet) => bet > 0 ? "$" + Number(bet) : "NO BET";

    private static string Class(byte tier) => tier == BattleRules.Classless ? "CLASSLESS" : tier == BattleRules.NoCar ? "NOT ON THE ROAD" : "CLASS " + BattleRules.ClassName(tier);

    private static string WithClass(CrewMember member, byte wanted)
    {
        var tier = Battle.ClassOf((byte)member.Slot);
        return $"{SafeText.Clean(member.Name, Protocol.MaxNameLength)}   {Class(tier)}{(wanted != BattleRules.Classless && tier < BattleRules.Classes && tier != wanted ? $", NEEDS {BattleRules.ClassName(wanted)}" : "")}";
    }

    // the usual size first
    private static IEnumerable<int> Sizes(int usual) => Enumerable.Range(1, usual).Where(s => BattleRules.Fits(s, usual)).Reverse();

    private static List<CrewMember> Online(CrewInfo crew) => crew.Members.Where(m => m.Slot >= 0).OrderByDescending(m => m.Rep).ToList();

    private static (string, string, string, string) BattleHeads()
    {
        if (!InBattle)
            return ("BATTLE", null, null, "");
        var now = Battle.Now;
        return (now.Stage switch
        {
            BattleStage.Offered => Battle.Side == 0 ? "YOUR CHALLENGE" : "CHALLENGE",
            BattleStage.LineUp => "LINE-UP",
            BattleStage.Over => "RESULT",
            _ => now.Rated ? "BATTLE" : "FRIENDLY BATTLE",
        }, null, null, now.Stage is BattleStage.Offered or BattleStage.LineUp ? $"{Battle.Left} S LEFT" : $"{now.Score[Battle.Side]} - {now.Score[1 - Battle.Side]}");
    }

    private static void BattleRows(List<Row> rows)
    {
        var crews = Hooks.Crews;
        var now = Battle.Now;
        var leader = crews.IsLeader;
        if (!InBattle)
        {
            var mine = Battle.Board.Of(crews.Mine.Name);
            var size = Battle.Board.Size;
            rows.Add(leader
                ? new Row { Name = "CHALLENGE A CREW", Value = string.Join(" OR ", Sizes(size).Reverse().Select(CrewBattle.Sides)).ToUpperInvariant(), Do = "Challenge", Run = AskChallenge }
                : new Row { Name = "CHALLENGE A CREW", Value = "YOUR LEADER DOES THIS" });
            rows.Add(new Row { Name = "BATTLE RATING", Value = $"{Number(mine.Rating)}   {mine.Wins}W {mine.Losses}L" });
            foreach (var past in Battle.Board.Past)
                rows.Add(new Row
                {
                    Name = "VS " + Crew(past.Rival), Tint = crews.ColourOf(past.Rival),
                    Value = $"{past.Result switch { 1 => past.Won > past.Lost ? "WON" : "THEY LEFT", 0 => past.Won < past.Lost ? "LOST" : "YOU LEFT", _ => past.Won > 0 ? "EVEN" : "VOID" }} {past.Won} - {past.Lost}   {(past.Rated ? CrewBattle.Signed(past.Change) : "FRIENDLY")}",
                });
            return;
        }
        var side = Battle.Side;
        var rival = now.Crews[1 - side];
        rows.Add(new Row { Name = "VS " + Crew(rival), Value = now.Rated ? $"RATING {Number(now.Ratings[1 - side])}" : "FRIENDLY", Tint = crews.ColourOf(rival) });
        if (now.Stage is BattleStage.Offered or BattleStage.LineUp)
        {
            if (now.Stage == BattleStage.Offered)
                rows.Add(new Row { Name = "DRIVERS", Value = $"{CrewBattle.Sides(now.Size).ToUpperInvariant()}, {CrewBattle.Races(now.Size).ToUpperInvariant()}" });
            rows.Add(new Row { Name = "ROUTE", Value = CrewBattle.RouteName(now.Route) });
            rows.Add(new Row { Name = "CLASS", Value = Class(now.Class) });
            rows.Add(new Row { Name = "BET A RACE", Value = Bet(now.Bet) });
        }
        switch (now.Stage)
        {
            case BattleStage.Offered when side == 0:
                rows.Add(new Row { Name = "WAITING FOR THEIR ANSWER", Value = leader ? "" : "YOUR LEADER ASKED", Do = leader ? "Take back" : null, Run = leader ? () => Battle.Send(BattleAction.Cancel) : null });
                break;
            case BattleStage.Offered when leader:
                rows.Add(new Row { Name = "ACCEPT", Value = "YOU PICK YOUR DRIVERS NEXT", Do = "Accept", Run = () => Battle.Send(BattleAction.Accept) });
                rows.Add(new Row { Name = "DECLINE", Value = "THEY CAN ASK AGAIN IN 5 MINUTES", Do = "Decline", Run = () => Battle.Send(BattleAction.Decline) });
                break;
            case BattleStage.Offered:
                rows.Add(new Row { Name = "YOUR LEADER ANSWERS THIS" });
                break;
            case BattleStage.LineUp:
                LineUp(rows, now, side, leader);
                break;
            default:
                for (var race = 0; race < now.Size; race++)
                {
                    var at = race;
                    var ours = race < now.Drivers[side].Count ? now.Drivers[side][race].Name : "";
                    var theirs = race < now.Drivers[1 - side].Count ? now.Drivers[1 - side][race].Name : "";
                    var state = race < now.Results.Count ? now.Results[race] == side ? "WON" : now.Results[race] == BattleRules.Void ? "VOID" : "LOST"
                        : race > now.Race || now.Stage == BattleStage.Over ? "" : now.Stage == BattleStage.Racing ? "RACING" : $"NEXT, {Battle.Left} S";
                    var swap = leader && now.Stage == BattleStage.Between && !now.Subbed[side] && race == now.Race;
                    rows.Add(new Row
                    {
                        Rank = (race + 1).ToString(), Name = $"{SafeText.Clean(ours, Protocol.MaxNameLength)}  VS  {SafeText.Clean(theirs, Protocol.MaxNameLength)}", Value = state,
                        Mine = race == now.Race && now.Stage != BattleStage.Over, Do = swap ? "Substitute" : null, Run = swap ? AskSubstitute : null,
                    });
                }
                break;
        }
    }

    private static void LineUp(List<Row> rows, BattleInfo now, int side, bool leader)
    {
        var online = Online(Hooks.Crews.Mine);
        if (_pickedFor != now.Id)
        {
            _pickedFor = now.Id;
            Picks.Clear();
        }
        Picks.RemoveAll(slot => !online.Exists(m => m.Slot == slot));
        foreach (var member in online)
            if (Picks.Count < now.Size && !Picks.Contains(member.Slot))
                Picks.Add(member.Slot);
        var locked = now.Locked[side];
        for (var race = 0; race < now.Size; race++)
        {
            var at = race;
            var name = locked && race < now.Drivers[side].Count ? $"{SafeText.Clean(now.Drivers[side][race].Name, Protocol.MaxNameLength)}   {Class(now.Drivers[side][race].Class)}" : leader && race < Picks.Count ? WithClass(online.Find(m => m.Slot == Picks[at]), now.Class) : "";
            rows.Add(new Row
            {
                Name = $"RACE {race + 1}", Value = name.Length > 0 ? name : "YOUR LEADER PICKS", Do = leader && !locked ? "Change" : null, Run = leader && !locked ? () => AskDriver(at) : null,
            });
        }
        if (locked)
            rows.Add(new Row { Name = "LOCKED IN", Value = $"WAITING FOR {Crew(now.Crews[1 - side])}" });
        else if (leader)
            rows.Add(new Row { Name = "LOCK IN", Value = "THIS LOCKS THE DRIVERS AND THEIR CARS", Do = "Lock in", Run = () => Battle.Send(BattleAction.Lock, slots: Picks.Select(s => (byte)s).ToArray()) });
    }

    private static void AskDriver(int race)
    {
        var online = Online(Hooks.Crews.Mine);
        AskChoice($"Who drives race {race + 1}?", "Driver", online.Select(m => WithClass(m, Battle.Now?.Class ?? BattleRules.Classless)).ToList(), Math.Max(0, online.FindIndex(m => race < Picks.Count && m.Slot == Picks[race])), picked =>
        {
            if (race >= Picks.Count)
                return;
            var other = Picks.IndexOf(online[picked].Slot);
            if (other >= 0)
                Picks[other] = Picks[race];
            Picks[race] = online[picked].Slot;
            _shownKey = null;
        });
    }

    private static void AskSubstitute()
    {
        var now = Battle.Now;
        var free = Online(Hooks.Crews.Mine).Where(m => !now.Drivers[Battle.Side].Exists(d => d.Slot == m.Slot)).ToList();
        if (free.Count == 0)
        {
            Tell("Nobody else of your crew is in this room");
            return;
        }
        AskChoice($"Who drives race {now.Race + 1} instead? You get one substitute a battle.", "Driver", free.Select(m => WithClass(m, now.Class)).ToList(), 0,
            picked => Battle.Send(BattleAction.Substitute, slots: (byte)free[picked].Slot));
    }

    private static void AskChallenge()
    {
        var crews = Hooks.Crews;
        var sizes = Sizes(Battle.Board.Size).ToList();
        var least = sizes[^1];
        var rivals = crews.All.Where(c => c != crews.Mine && Online(c).Count >= least).OrderByDescending(c => Battle.Board.Of(c.Name).Rating).ToList();
        if (rivals.Count == 0)
        {
            Tell($"No other crew has {(least == 1 ? "a driver" : $"{least} drivers")} in this room right now");
            return;
        }
        var stakes = new[] { 0 }.Concat(Bets.Stakes).ToList();
        CloseWarn();
        var fields = new Il2CppList.List<UIWarnField>();
        UIWarnChoice Add(string label, IEnumerable<string> names, int start = 0)
        {
            var options = new Il2CppList.List<string>();
            foreach (var name in names)
                options.Add(name);
            var choice = new UIWarnChoice(label, options.Cast<Il2CppList.IReadOnlyList<string>>(), start, null, true);
            fields.Add(choice);
            Choices.Add(choice);
            return choice;
        }
        var crew = Add("Crew", rivals.Select(c => $"{Crew(c.Name)}  {Battle.Board.Of(c.Name).Rating}  ({Online(c).Count} HERE)"));
        var drivers = Add("Drivers", sizes.Select(s => $"{CrewBattle.Sides(s)}, {CrewBattle.Races(s)}"), Math.Max(0, sizes.FindIndex(s => Online(crews.Mine).Count >= s)));
        var route = Add("Route", BattleRules.Routes.Select(CrewBattle.RouteName));
        var tiers = Enumerable.Range(0, BattleRules.Classes).Select(t => (byte)t).Prepend(BattleRules.Classless).ToList();
        var tier = Add("Class", tiers.Select(Class));
        var bet = Add("Bet a race", stakes.Select(Bet));
        _warn = UIHints.OpenWarn("Challenge a crew. Every race is one against one, the other drivers watch. In a class battle every car is exactly that class.", fields.Cast<Il2CppList.IReadOnlyList<UIWarnField>>(), false, OnlineScreen.Pack(
            Hint("Challenge", InputActionId.NavConfirm, () =>
            {
                var to = rivals[Mathf.Clamp(crew.Index, 0, rivals.Count - 1)].Name;
                var on = BattleRules.Routes[Mathf.Clamp(route.Index, 0, BattleRules.Routes.Length - 1)];
                var stake = stakes[Mathf.Clamp(bet.Index, 0, stakes.Count - 1)];
                var only = tiers[Mathf.Clamp(tier.Index, 0, tiers.Count - 1)];
                var each = (byte)sizes[Mathf.Clamp(drivers.Index, 0, sizes.Count - 1)];
                CloseWarn();
                Battle.Send(BattleAction.Offer, to, on, stake, only, each);
            }),
            Hint("Cancel", InputActionId.NavCancel, CloseWarn)));
    }
}
#endif
