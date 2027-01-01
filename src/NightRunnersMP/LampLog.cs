using System.Collections.Generic;
using System.Text;
using BepInEx.Logging;
using PlanetJem.Multiplayer;
using UnityEngine;

namespace NightRunnersMP;

// logs which rear lights each car wears here, to lay next to the same line in its driver's log
internal sealed class LampLog
{
    private const float CheckEvery = 2f;

    private readonly ManualLogSource _log;
    private readonly Dictionary<int, string> _told = new();
    private float _checkAt;
    private int _next = -1;

    public LampLog(ManualLogSource log) => _log = log;

    public void Clear() => _told.Clear();

    public void Tick(NetCars cars, ModSession session)
    {
        if (Time.unscaledTime < _checkAt)
            return;
        _checkAt = Time.unscaledTime + CheckEvery;
        var all = cars.netCars_;
        for (var i = 0; i <= all.Length; i++)
        {
            _next = _next + 1 >= all.Length ? -1 : _next + 1;
            var car = _next < 0 ? GodConstant.Instance?.playerCar : all[_next]?.Car;
            if (car == null)
                continue;
            var worn = Read(car);
            if (_told.TryGetValue(_next, out var told) && told == worn)
                return;
            _told[_next] = worn;
            _log.LogInfo($"Rear lights of {(_next < 0 ? "my own car" : $"{session.NameOf((byte)_next)}'s car")}: {worn}");
            return;
        }
    }

    private static string Read(Component car)
    {
        var text = new StringBuilder(car.name);
        foreach (var part in car.GetComponentsInChildren<CarPart>(true))
        {
            if (part.partType != CarPart.PartType.ext_rearlights)
                continue;
            text.Append($"; {part.name} #{part.carPart_saveIndex}{(part.gameObject.activeInHierarchy ? "" : " off")} on {part.transform.parent?.name}, sub parts ");
            if (part.subParts != null)
                foreach (var sub in part.subParts)
                    text.Append(sub == null ? '-' : sub.isBeingUsed ? '1' : '0');
        }
        var light = car.GetComponentInChildren<CarLight>(true);
        if (light != null)
            text.Append($"; lenses run {Name(light.rearRunning)}, trunk run {Name(light.rearRunning_TRUNK)}, brake {Name(light.rearBrake)}, trunk brake {Name(light.rearBrake_TRUNK)}, reverse {Name(light.rearRev)}, turn {Name(light.rearIndi)}");
        return text.ToString();
    }

    private static string Name(GameObject lens) => lens == null ? "none" : $"{lens.transform.parent?.name}/{lens.name}";
}
