#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.IO;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace NightRunnersMP;

// cars from the cars page cost nothing, so they sell for nothing. kept next to the save as "save id:model" lines
internal static class FreeCars
{
    private const string FileName = "NRMP-free-cars.txt";

    private static ManualLogSource _log;
    private static HashSet<string> _known;

    private static string FilePath => Path.Combine(Application.persistentDataPath, FileName);

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        harmony.Patch(AccessTools.Method(typeof(CarData), nameof(CarData.getCar_value)), postfix: new HarmonyMethod(typeof(FreeCars), nameof(Value)));
    }

    public static void Add(int saveId, car_carOrigin.ModelType model)
    {
        try
        {
            Load();
            // a sold car's save id can come back on another car
            var owned = new HashSet<string>();
            foreach (var car in GodConstant.Instance.allOwnedCars)
                owned.Add(Key(car.saveID, car.modelType));
            _known.IntersectWith(owned);
            _known.Add(Key(saveId, model));
            File.WriteAllLines(FilePath, _known);
        }
        catch (Exception e)
        {
            _log.LogError($"Free cars: {e.Message}");
        }
    }

    private static string Key(int saveId, car_carOrigin.ModelType model) => $"{saveId}:{(int)model}";

    private static void Load() => _known ??= File.Exists(FilePath) ? new HashSet<string>(File.ReadAllLines(FilePath)) : new HashSet<string>();

    private static void Value(CarData __instance, ref int __result)
    {
        try
        {
            Load();
            var car = __instance.carLocal;
            if (_known.Count > 0 && car != null && car.carOrigin != null && _known.Contains(Key(car.carLocal_saveID, car.carOrigin.modelType)))
                __result = 0;
        }
        catch (Exception e)
        {
            _log.LogError($"Free cars: {e.Message}");
        }
    }
}
#endif
