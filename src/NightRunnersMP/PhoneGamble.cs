#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using BepInEx.Logging;
using HarmonyLib;
using NightRunnersMP.Shared;
using PlanetJem.Input;
using PlanetJem.Phone;
using UnityEngine;

namespace NightRunnersMP;

// a Gamble row on the game's phone while watching a race: pick a racer, pick a stake, on the phone's own text screen
internal static class PhoneGamble
{
    public sealed class Host
    {
        public Bets Bets;
        public Func<byte> Watched;
        public Func<byte, string> NameOf;
    }

    private enum Step { Racer, Stake }

    private const string Title = "GAMBLE";
    private const string Label = "Gamble";
    private const float DrawEvery = 0.25f;
    private const float NoteSeconds = 4f;
    private const int Window = 5;

    public static Host Hooks;
    private static ManualLogSource _log;
    private static IntPtr _phone;
    private static IntPtr _item;
    private static UIPhoneMenuItemView _view;
    private static bool _open;
    private static Step _step;
    private static int _focus;
    private static int _stake;
    private static byte _pick;
    private static string _note;
    private static float _noteUntil;
    private static float _drawn;
    private static string _body = "";

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        var item = typeof(PhoneRacesItem);
        harmony.Patch(AccessTools.Method(item, nameof(PhoneRacesItem.IsVisible)), postfix: new HarmonyMethod(typeof(PhoneGamble), nameof(Visible)));
        harmony.Patch(AccessTools.Method(item, nameof(PhoneRacesItem.Activate)), new HarmonyMethod(typeof(PhoneGamble), nameof(Activate)));
        var phone = typeof(PhoneController);
        harmony.Patch(AccessTools.Method(phone, "RouteText"), new HarmonyMethod(typeof(PhoneGamble), nameof(RouteText)));
        harmony.Patch(AccessTools.Method(phone, "UpdateRaised"), postfix: new HarmonyMethod(typeof(PhoneGamble), nameof(Screens)));
        foreach (var name in new[] { "PrepareMenu", "RaisePhone" })
            harmony.Patch(AccessTools.Method(phone, name), postfix: new HarmonyMethod(typeof(PhoneGamble), nameof(Relabel)));
    }

    private static bool Usable => Hooks != null && Bets.Enabled && Hooks.Watched() != Protocol.NoSlot;

    private static void Visible(PhoneRacesItem __instance, ref bool __result)
    {
        if (_item != IntPtr.Zero && __instance.Pointer == _item)
            __result = Usable;
    }

    private static bool Activate(PhoneRacesItem __instance, PhoneController phone)
    {
        if (_item == IntPtr.Zero || __instance.Pointer != _item)
            return true;
        Guarded(() => Open(phone));
        return false;
    }

    private static bool RouteText(PhoneController __instance, bool confirm, bool cancel)
    {
        if (!_open)
            return true;
        Guarded(() =>
        {
            var move = PhoneKeys.Move();
            if (confirm || cancel || move != 0)
                Route(__instance, confirm, cancel, confirm || cancel ? 0 : move);
        });
        return false;
    }

    // the game only shows its text screen while it has a message to show
    private static void Screens(PhoneController __instance)
    {
        if (!_open || __instance.screen_ != PhoneScreen.Text)
            return;
        Guarded(() =>
        {
            if (!__instance.textScreen_.activeSelf)
                __instance.textScreen_.SetActive(true);
            if (__instance.textBodyText_.Text != _body)
                Draw(__instance);
        });
    }

    private static void Relabel()
    {
        Guarded(() =>
        {
            if (_view != null)
                _view.label_.SetText(Label);
        });
    }

    public static void Tick()
    {
        if (Hooks == null)
            return;
        Guarded(() =>
        {
            var phone = PhoneController.Current;
            if (phone == null)
            {
                _phone = IntPtr.Zero;
                _open = false;
                return;
            }
            if (phone.Pointer != _phone)
                AddRow(phone);
            if (!_open)
                return;
            if (!PhoneController.IsRaised || phone.screen_ != PhoneScreen.Text)
            {
                _open = false;
                return;
            }
            if (!Usable)
            {
                Close(phone);
                return;
            }
            if (Time.unscaledTime - _drawn >= DrawEvery)
                Draw(phone);
        });
    }

    // the game builds its rows once, in Awake, from a fixed list: mine goes on the end with one of its own row types behind it
    private static void AddRow(PhoneController phone)
    {
        _phone = phone.Pointer;
        _open = false;
        var item = new PhoneRacesItem();
        var view = UnityEngine.Object.Instantiate(phone.menuItemTemplate_, phone.menuContent_, false);
        var row = new PhoneController.MenuRow { Item = item, View = view, Visible = false };
        phone.menuRows_.Add(row);
        _item = item.Pointer;
        _view = view;
        view.label_.SetText(Label);
        _log.LogInfo($"Phone: Gamble row added, {phone.menuRows_.Count} rows");
    }

    private static void Open(PhoneController phone)
    {
        _open = true;
        _step = Step.Racer;
        _focus = 0;
        _note = null;
        phone.SetScreen(PhoneScreen.Text);
        Draw(phone);
        _log.LogInfo("Phone: Gamble opened");
    }

    private static void Close(PhoneController phone)
    {
        _open = false;
        if (phone.screen_ == PhoneScreen.Text)
            phone.SetScreen(PhoneScreen.Home);
    }

    private static List<int> Stakes(LiveRace race) => Bets.Stakes.Where(s => s <= Bets.Wallet).ToList();

    private static void Route(PhoneController phone, bool confirm, bool cancel, int move)
    {
        var bets = Hooks.Bets;
        if (bets.RaceOf(Hooks.Watched()) is not { } race)
        {
            if (cancel || confirm)
                Close(phone);
            return;
        }
        var canBet = race.Pick == Protocol.NoSlot && bets.OpenLeft(race, Time.unscaledTime) > 0;
        if (_step == Step.Racer)
        {
            if (cancel || confirm && !canBet)
            {
                Close(phone);
                return;
            }
            if (move != 0)
                _focus = (_focus + move + 2) % 2;
            if (confirm)
            {
                _pick = _focus == 0 ? race.First : race.Second;
                _stake = 0;
                _step = Step.Stake;
            }
        }
        else
        {
            var stakes = Stakes(race);
            if (cancel || !canBet || stakes.Count == 0)
                _step = Step.Racer;
            else if (move != 0)
                _stake = (_stake + move + stakes.Count) % stakes.Count;
            else if (confirm)
            {
                var amount = stakes[Math.Clamp(_stake, 0, stakes.Count - 1)];
                bets.Place(race.Id, _pick, amount);
                _note = $"Sent: {amount:N0} on {Hooks.NameOf(_pick)}";
                _noteUntil = Time.unscaledTime + NoteSeconds;
                _step = Step.Racer;
            }
        }
        Draw(phone);
    }

    private static void Draw(PhoneController phone)
    {
        _drawn = Time.unscaledTime;
        var bets = Hooks.Bets;
        var text = new StringBuilder();
        var right = "";
        if (bets.RaceOf(Hooks.Watched()) is not { } race)
            text.Append("This race is over");
        else
        {
            var first = Hooks.NameOf(race.First);
            var second = Hooks.NameOf(race.Second);
            var open = bets.OpenLeft(race, Time.unscaledTime);
            var picking = _step == Step.Stake && race.Pick == Protocol.NoSlot && open > 0;
            if (!picking)
            {
                text.Append(first).Append(" vs ").Append(second).Append('\n');
                if (race.Wager > 0)
                    text.Append("Racing for ").Append(race.Wager.ToString("N0")).Append('\n');
                text.Append("Pool ").Append(race.FirstPool.ToString("N0")).Append(" / ").Append(race.SecondPool.ToString("N0")).Append('\n');
            }
            if (race.Pick != Protocol.NoSlot)
                text.Append("Your bet: ").Append(race.Stake.ToString("N0")).Append(" on ").Append(Hooks.NameOf(race.Pick));
            else if (open <= 0)
                text.Append("Bets are closed");
            else if (_step == Step.Racer)
            {
                text.Append("Bets close in ").Append(open).Append(" s\n\n");
                text.Append(_focus == 0 ? "> " : "  ").Append(first).Append('\n');
                text.Append(_focus == 1 ? "> " : "  ").Append(second);
                right = "Pick";
            }
            else
            {
                var stakes = Stakes(race);
                text.Append("Bets close in ").Append(open).Append(" s\n");
                text.Append("Bet on ").Append(Hooks.NameOf(_pick)).Append("\n\n");
                if (stakes.Count == 0)
                    text.Append("You can't afford the smallest bet");
                else
                {
                    var picked = Math.Clamp(_stake, 0, stakes.Count - 1);
                    var top = Math.Clamp(picked - Window / 2, 0, Math.Max(0, stakes.Count - Window));
                    text.Append(string.Join("\n", stakes.Skip(top).Take(Window).Select((s, i) => (top + i == picked ? "> " : "  ") + s.ToString("N0"))));
                    right = "Bet";
                }
            }
            if (_note != null && Time.unscaledTime < _noteUntil && race.Pick == Protocol.NoSlot)
                text.Append("\n\n").Append(_note);
        }
        _body = text.ToString();
        phone.textFromText_.SetText(Title);
        phone.textBodyText_.SetText(_body);
        SoftKey(phone.softKeyLeft_, InputActionId.NavCancel, "Back", phone);
        SoftKey(phone.softKeyRight_, InputActionId.NavConfirm, right, phone);
    }

    private static void SoftKey(PlanetJem.UI.Components.UIText key, InputActionId action, string label, PhoneController phone)
    {
        if (key == null)
            return;
        if (label.Length == 0)
        {
            key.SetText("");
            return;
        }
        try
        {
            PhoneController.SetSoftKey(key, action, label, phone.GlyphStyle);
        }
        catch (Exception)
        {
            key.SetText(label);
        }
    }

    // rig: mp GameWatch phone_<what>
    public static string Test(string what)
    {
        var phone = PhoneController.Current;
        if (phone == null)
            return "no phone";
        switch (what)
        {
            case "raise":
                phone.RaiseByPlayer();
                break;
            case "lower":
                PhoneController.Lower();
                break;
            case "open":
                if (!Usable)
                    return "not watching a race, or betting is off";
                Open(phone);
                break;
            case "confirm":
                Route(phone, true, false, 0);
                break;
            case "cancel":
                Route(phone, false, true, 0);
                break;
            case "down":
                Route(phone, false, false, 1);
                break;
            case "up":
                Route(phone, false, false, -1);
                break;
        }
        var rows = string.Join(", ", Enumerable.Range(0, phone.menuRows_.Count).Select(i => phone.menuRows_[i]).Select(r => $"{(r.Visible ? "" : "(hidden) ")}{r.View.label_.Text}"));
        return $"raised {PhoneController.IsRaised}, screen {phone.screen_}, gamble {(_open ? $"open, {_step}" : "closed")}, rows: {rows} | {_body.Replace("\n", " / ")}";
    }

    private static void Guarded(Action run)
    {
        try
        {
            run();
        }
        catch (Exception e)
        {
            _open = false;
            _log.LogError($"Phone: {e}");
        }
    }
}
#endif
