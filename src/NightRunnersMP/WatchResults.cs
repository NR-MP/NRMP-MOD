#if GAME_ONLINE
using BepInEx.Logging;
using PlanetJem.GameCamera;
using PlanetJem.UI;
using UnityEngine;

namespace NightRunnersMP;

// the game's own results page with the times of the racers i'm watching
internal sealed class WatchResults
{
    private const float MaxSeconds = 30f;

    public readonly record struct Row(string Name, int Hundredths, int Wins);

    private readonly ManualLogSource _log;
    private CinematicScreen _page;
    private GameObject _camera;
    private float _heat;
    private float _until;

    public WatchResults(ManualLogSource log) => _log = log;

    public bool Open { get; private set; }

    public bool Done => _page == null || _page.ContinuePressed || _page.Mode == CinematicScreen.ScreenMode.Off || Time.unscaledTime > _until;

    public void Show(Row first, Row second, int needed)
    {
        var god = GodConstant.Instance;
        if (Open || god == null || god.gameIsPaused || CinematicScreen.IsActive)
            return;
        _camera = DrivingCamera.Current?.gameObject;
        _heat = god.UI_Data.UI_moneyRepHeat.alpha;
        Open = true;
        _until = Time.unscaledTime + MaxSeconds;
        _page = god.OpenRaceResults(false);
        if (_page == null)
        {
            Close();
            return;
        }
        // closing by itself it leaves the screen black for the next round
        _page.HoldContinue = true;
        _page.Mode = CinematicScreen.ScreenMode.RaceResultsHeat;
        var slots = _page.racerSlots_;
        for (var i = 0; i < slots.Length; i++)
        {
            slots[i].Root.SetActive(i < 2);
            if (i >= 2)
                continue;
            var row = i == 0 ? first : second;
            slots[i].Name.SetText(row.Name);
            slots[i].Time.SetText(Clock(row.Hundredths));
            slots[i].Wins.SetText(needed > 0 ? $"{row.Wins} / {needed}" : "");
        }
        _page.raceResults_.SetActive(true);
        _page.screen_ = 0;
        _page.ShowScreen(0);
        _page.gameObject.SetActive(true);
        _log.LogInfo($"Watch: results, {first.Name} {Clock(first.Hundredths)}, {second.Name} {Clock(second.Hundredths)}");
    }

    public void Close()
    {
        if (!Open)
            return;
        Open = false;
        if (_page != null)
        {
            _page.HideScreens();
            Object.Destroy(_page.gameObject);
        }
        _page = null;
        if (_camera != null)
            _camera.SetActive(true);
        _camera = null;
        var god = GodConstant.Instance;
        if (god == null)
            return;
        StatusBanner.RestoreAfterOverlay();
        god.gameIsPaused = false;
        god.UnfreezeVehicles(true, true);
        god.UI_Data.UI_moneyRepHeat.alpha = _heat;
    }

    private static string Clock(int hundredths) =>
        hundredths > 0 ? $"{hundredths / 6000:00}:{hundredths / 100 % 60:00}.{hundredths % 100:00}" : "DNF";
}
#endif
