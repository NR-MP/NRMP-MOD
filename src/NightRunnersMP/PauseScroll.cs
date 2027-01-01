#if GAME_ONLINE
using System;
using BepInEx.Logging;
using HarmonyLib;
using PlanetJem.Input;
using PlanetJem.UI;
using PlanetJem.UI.Pause;
using UnityEngine;
using UnityEngine.UI;

namespace NightRunnersMP;

// the pause screen has room for two rows of tiles, with more the menu scrolls along with the pick
internal static class PauseScroll
{
    private const int Shown = 2;
    private const float ArrowSize = 18f;
    private const float ArrowGap = 13f;
    // below the tiles is more room than above, this evens it out
    private const float Down = 6f;

    private static ManualLogSource _log;
    private static int _top;
    private static Image _more;
    private static Image _back;
    private static bool _failed;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        var me = typeof(PauseScroll);
        harmony.Patch(AccessTools.Method(typeof(PauseHomePage), nameof(PauseHomePage.Enter)), postfix: new HarmonyMethod(me, nameof(Entered)));
        harmony.Patch(AccessTools.Method(typeof(PauseHomePage), nameof(PauseHomePage.Tick)), postfix: new HarmonyMethod(me, nameof(Ticked)));
    }

    private static void Entered(PauseHomePage __instance) => Run(__instance, false);

    private static void Ticked(PauseHomePage __instance) => Run(__instance, true);

    private static void Run(PauseHomePage home, bool wheel)
    {
        if (_failed)
            return;
        try
        {
            var grid = home.grid_;
            if (grid == null || grid.Count == 0)
                return;
            if (wheel)
                Wheel(home, grid);
            Fit(grid);
        }
        catch (Exception e)
        {
            _failed = true;
            _log.LogError($"Pause menu scroll: {e}");
        }
    }

    private static void Wheel(PauseHomePage home, PauseTileGrid grid)
    {
        var turned = GameInput.Axis(InputActionId.NavMouseScroll);
        if (turned == 0f || !grid.Move(0, turned > 0f ? -1 : 1))
            return;
        UISounds.PlayPressRetrigger();
        home.Remember();
    }

    private static void Fit(PauseTileGrid grid)
    {
        var rows = grid.rows_[grid.Count - 1] + 1;
        var row = grid.rows_[grid.Focus];
        _top = rows <= Shown ? 0 : Mathf.Clamp(_top, Mathf.Max(0, row - Shown + 1), Mathf.Min(row, rows - Shown));
        Arrow(ref _more, grid, rows > Shown + _top, -1f);
        Arrow(ref _back, grid, _top > 0, 1f);
        if (rows <= Shown)
            return;
        var pitch = grid.cellSize_.y + grid.spacing_.y;
        for (var i = 0; i < grid.Count; i++)
        {
            var line = grid.rows_[i] - _top;
            var view = grid.views_[i];
            var shown = line >= 0 && line < Shown;
            if (view.gameObject.activeSelf != shown)
                view.gameObject.SetActive(shown);
            view.transform.Cast<RectTransform>().anchoredPosition = new Vector2(grid.positions_[i].x, ((Shown - 1) * 0.5f - line) * pitch - Down);
        }
    }

    private static void Arrow(ref Image arrow, PauseTileGrid grid, bool shown, float side)
    {
        if (arrow == null)
        {
            if (!shown)
                return;
            var made = new GameObject("nrmp more") { layer = grid.gameObject.layer };
            var rect = made.AddComponent<RectTransform>();
            rect.SetParent(grid.transform, false);
            rect.sizeDelta = Vector2.one * ArrowSize;
            rect.localScale = new Vector3(1f, side, 1f);
            arrow = made.AddComponent<Image>();
            arrow.sprite = TileIcon.Draw(new (float, float)[] { (2, 14), (32, 50), (62, 14) });
            arrow.raycastTarget = false;
            _log.LogInfo($"Pause menu scroll: {grid.Count} tiles in {grid.columns_} columns, cell {grid.cellSize_.x}x{grid.cellSize_.y}, gap {grid.spacing_.x}x{grid.spacing_.y}, area {grid.transform.Cast<RectTransform>().rect}");
        }
        if (arrow.gameObject.activeSelf != shown)
            arrow.gameObject.SetActive(shown);
        var edge = (Shown * grid.cellSize_.y + (Shown - 1) * grid.spacing_.y) * 0.5f;
        arrow.rectTransform.anchoredPosition = new Vector2(0f, side * (edge + ArrowGap) - Down);
    }
}
#endif
