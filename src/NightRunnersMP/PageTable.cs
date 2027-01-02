#if GAME_ONLINE
using System;
using System.Collections.Generic;
using BepInEx.Logging;
using PlanetJem.Input;
using PlanetJem.UI.Components;
using PlanetJem.UI.Hints;
using PlanetJem.UI.Pause;
using UnityEngine;

namespace NightRunnersMP;

// the mod's pages are drawn on a copy of the game's online page: its tab row, column heads, rows and colours
internal sealed class PageTable
{
    public const int NameCell = 0;
    public const int ValueCell = 1;
    public const int PlaceCell = 2;
    public const int RepCell = 3;
    public const int MaxTabs = 6;

    private static PageTable _made;
    private static bool _refused;

    private readonly PauseOnlinePage _view;
    private readonly string _tabHint;
    private string _tabsKey;
    private string _columnsKey;
    private UIText _lastTab;
    private readonly float _barRight;
    private float _barCut;

    private PageTable(PauseOnlinePage view, string tabHint)
    {
        _view = view;
        _tabHint = tabHint;
        _barRight = Bar(view.list_.template_).offsetMax.x;
    }

    public Canvas Canvas => _view.canvas_;

    public PauseLcdList List => _view.list_;

    public UIText Text()
    {
        var copy = UnityEngine.Object.Instantiate(_view.status_.gameObject);
        // the page switches its status line off while it's empty
        copy.SetActive(true);
        return copy.GetComponent<UIText>();
    }

    public Color Normal => _view.normalColor_;

    public Color Head => _view.header_.GetCell(NameCell).Color;

    public Color Mine => _view.playerColor_;

    public static PageTable For(PauseController pause, ManualLogSource log)
    {
        if (_made != null && _made._view != null)
            return _made;
        _made = null;
        if (_refused)
            return null;
        try
        {
            var from = pause.home_.OnlinePage;
            var copy = UnityEngine.Object.Instantiate(from.gameObject, from.transform.parent);
            copy.name = "NRMP page";
            var view = copy.GetComponent<PauseOnlinePage>();
            if (view == null || view.canvas_ == null || view.canvas_ == from.canvas_ || view.tabs_ == from.tabs_ || view.list_ == from.list_)
            {
                UnityEngine.Object.Destroy(copy);
                _refused = true;
                log.LogError("Page table: the online page's copy shares its parts with the original, the mod's pages keep the game's own look");
                return null;
            }
            view.enabled = false;
            // rows the original had built come along as loose objects, the copy's own list starts empty
            foreach (var row in view.list_.GetComponentsInChildren<PauseLcdRow>(true))
            {
                if (row != view.list_.template_ && row != view.header_ && row != view.tabs_)
                    UnityEngine.Object.Destroy(row.gameObject);
            }
            if (from.layoutRead_)
            {
                view.headerPosition_ = from.headerPosition_;
                view.listTop_ = from.listTop_;
                view.statusTop_ = from.statusTop_;
                view.layoutRead_ = true;
            }
            else
                view.ReadLayout();
            if (view.rank_ != null)
                view.rank_.gameObject.SetActive(false);
            if (view.sortArrow_ != null)
                view.sortArrow_.gameObject.SetActive(false);
            view.SetStatus("");
            view.canvas_.gameObject.SetActive(false);
            var label = from.hintTabs_.Label;
            _made = new PageTable(view, string.IsNullOrEmpty(label) ? "Tab" : label);
            log.LogInfo($"Page table: made from the online page, layout {(from.layoutRead_ ? "taken over" : "read")}, tab hint \"{_made._tabHint}\"");
            return _made;
        }
        catch (Exception e)
        {
            _refused = true;
            log.LogError($"Page table: {e}");
            return null;
        }
    }

    public void Show(bool shown)
    {
        _view.canvas_.gameObject.SetActive(shown);
        if (!shown)
            return;
        _tabsKey = null;
        _columnsKey = null;
        _barCut = 0f;
    }

    public void Tabs(IList<string> names, int active)
    {
        var key = string.Join("\t", names) + "\t" + active;
        if (key == _tabsKey)
            return;
        _tabsKey = key;
        var count = Math.Min(names.Count, MaxTabs);
        for (var i = 0; i < count; i++)
            _view.tabs_.SetText(i, names[i]);
        _view.ShowTabs(true);
        _view.LayOutTabs(count, active);
        LastTab(names.Count > MaxTabs ? names[MaxTabs] : null, active);
    }

    // the game's page only has six tabs
    private void LastTab(string name, int active)
    {
        if (name == null)
        {
            _lastTab?.gameObject.SetActive(false);
            return;
        }
        UIText first = _view.tabs_.GetCell(0), second = _view.tabs_.GetCell(1), last = _view.tabs_.GetCell(MaxTabs - 1);
        if (_lastTab == null)
            _lastTab = UnityEngine.Object.Instantiate(last.gameObject, last.transform.parent).GetComponent<UIText>();
        var gap = Left(second) - Left(first) - Width(first);
        _lastTab.gameObject.SetActive(true);
        _lastTab.SetText(name);
        _lastTab.RectTransform.anchoredPosition = last.RectTransform.anchoredPosition + new Vector2(Width(last) + gap, 0f);
        _lastTab.Color = active == MaxTabs ? Mine : active == 0 ? second.Color : first.Color;
    }

    private static float Left(UIText text) => text.RectTransform.anchoredPosition.x;

    private static float Width(UIText text) => text.GetPreferredValues(text.Text, float.PositiveInfinity, float.PositiveInfinity).x;

    // four columns with a place, two wide ones without
    public void Columns(string name, string rep, string place, string value)
    {
        var four = place != null;
        var key = $"{name}\t{rep}\t{place}\t{value}";
        if (key != _columnsKey)
        {
            _columnsKey = key;
            _view.wideColumns_ = !four;
            _view.placeColumn_ = four;
            _view.ApplyColumns(_view.header_);
            _view.SetHeader(name, value);
            if (four)
            {
                _view.header_.SetText(PlaceCell, place);
                _view.header_.SetText(RepCell, rep);
            }
        }
    }

    public void NoTabs()
    {
        if (_tabsKey == "")
            return;
        _tabsKey = "";
        _view.ShowTabs(false);
    }

    // how much of the selection bar's right end is left off
    public void CutBar(float width) => _barCut = width;

    private static RectTransform Bar(PauseLcdRow row) => row.focus_.transform.Cast<RectTransform>();

    public void Rows(int count, string status)
    {
        _view.list_.Build(count, true);
        foreach (var row in _view.list_.rows_)
        {
            var bar = Bar(row);
            bar.offsetMax = new Vector2(_barRight - _barCut, bar.offsetMax.y);
        }
        _view.ApplyColumns();
        _view.SetStatus(count == 0 ? status ?? "" : "");
    }

    public UIHintAction TabHint() => new(_tabHint, InputActionId.NavPrev, InputActionId.NavNext, InputTrigger.Pressed);

    public static int TabStep() => GameInput.Released(InputActionId.NavNext) ? 1 : GameInput.Released(InputActionId.NavPrev) ? -1 : 0;
}
#endif
