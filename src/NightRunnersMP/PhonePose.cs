#if GAME_ONLINE
using System;
using System.Linq;
using System.Text;
using BepInEx.Logging;
using HarmonyLib;
using PlanetJem.Input;
using PlanetJem.Phone;
using UnityEngine;

namespace NightRunnersMP;

// a Pose row on the game's phone while on foot: a list on the phone's own text screen, confirm strikes the pose and puts the phone away
internal static class PhonePose
{
    private const string Title = "POSE";
    private const string Label = "Pose";
    private const string Stop = "Stop posing";
    private const int Window = 7;

    private static ManualLogSource _log;
    private static IntPtr _phone;
    private static IntPtr _item;
    private static UIPhoneMenuItemView _view;
    private static bool _open;
    private static int _focus;
    private static string _body = "";

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        var item = typeof(PhoneRacesItem);
        harmony.Patch(AccessTools.Method(item, nameof(PhoneRacesItem.IsVisible)), postfix: new HarmonyMethod(typeof(PhonePose), nameof(Visible)));
        harmony.Patch(AccessTools.Method(item, nameof(PhoneRacesItem.Activate)), new HarmonyMethod(typeof(PhonePose), nameof(Activate)));
        var phone = typeof(PhoneController);
        harmony.Patch(AccessTools.Method(phone, "RouteText"), new HarmonyMethod(typeof(PhonePose), nameof(RouteText)));
        harmony.Patch(AccessTools.Method(phone, "UpdateRaised"), postfix: new HarmonyMethod(typeof(PhonePose), nameof(Screens)));
        foreach (var name in new[] { "PrepareMenu", "RaisePhone" })
            harmony.Patch(AccessTools.Method(phone, name), postfix: new HarmonyMethod(typeof(PhonePose), nameof(Relabel)));
    }

    private static void Visible(PhoneRacesItem __instance, ref bool __result)
    {
        if (_item != IntPtr.Zero && __instance.Pointer == _item)
            __result = Poses.CanPose;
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
            if (!Poses.On)
            {
                Close(phone);
                return;
            }
        });
    }

    // same trick as the Gamble row: the game builds its rows once, mine goes on the end with one of its own row types behind it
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
        _log.LogInfo($"Phone: Pose row added, {phone.menuRows_.Count} rows");
    }

    private static int Rows => Poses.All.Length + 1;

    private static void Open(PhoneController phone)
    {
        _open = true;
        var mine = Array.FindIndex(Poses.All, p => p.Id == Poses.Mine);
        _focus = mine >= 0 ? mine + 1 : Math.Clamp(_focus, 1, Rows - 1);
        phone.SetScreen(PhoneScreen.Text);
        Draw(phone);
    }

    private static void Close(PhoneController phone)
    {
        _open = false;
        if (phone.screen_ == PhoneScreen.Text)
            phone.SetScreen(PhoneScreen.Home);
    }

    private static void Route(PhoneController phone, bool confirm, bool cancel, int move)
    {
        if (cancel)
        {
            Close(phone);
            return;
        }
        if (move != 0)
            _focus = (_focus + move + Rows) % Rows;
        if (confirm)
        {
            Poses.Strike(_focus == 0 ? (byte)0 : Poses.All[_focus - 1].Id);
            _open = false;
            PhoneController.Lower();
            return;
        }
        Draw(phone);
    }

    private static void Draw(PhoneController phone)
    {
        var text = new StringBuilder();
        var first = Math.Clamp(_focus - Window / 2, 0, Math.Max(0, Rows - Window));
        for (var row = first; row < Math.Min(Rows, first + Window); row++)
        {
            var name = row == 0 ? Stop : Poses.All[row - 1].Name;
            var held = row > 0 && Poses.All[row - 1].Id == Poses.Mine;
            text.Append(row == _focus ? "> " : "  ").Append(name).Append(held ? " *" : "").Append('\n');
        }
        _body = text.ToString().TrimEnd('\n');
        phone.textFromText_.SetText(Title);
        phone.textBodyText_.SetText(_body);
        SoftKey(phone.softKeyLeft_, InputActionId.NavCancel, "Back", phone);
        SoftKey(phone.softKeyRight_, InputActionId.NavConfirm, _focus == 0 ? "Stop" : "Pose", phone);
    }

    private static void SoftKey(PlanetJem.UI.Components.UIText key, InputActionId action, string label, PhoneController phone)
    {
        if (key == null)
            return;
        try
        {
            PhoneController.SetSoftKey(key, action, label, phone.GlyphStyle);
        }
        catch (Exception)
        {
            key.SetText(label);
        }
    }

    // rig: mp PoseTest phone_<what>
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
        return $"raised {PhoneController.IsRaised}, screen {phone.screen_}, pose list {(_open ? $"open at {_focus}" : "closed")}, rows: {rows} | {_body.Replace("\n", " / ")}";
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
