#if GAME_ONLINE
using System;
using System.Reflection;
using BepInEx.Logging;
using PlanetJem.Multiplayer;

namespace NightRunnersMP;

// 3.4.7 shows other players' cars only when their chassis is on the game's own list, the rest become a stand-in. looked up by name, 3.4.6 has no such list
internal static class CarRules
{
    private static object _list;
    private static MethodInfo _add;

    // for a car another mod added
    public static void Allow(car_carOrigin.ChassisType chassis) => _add?.Invoke(_list, new object[] { chassis });

    public static void Open(ManualLogSource log)
    {
        try
        {
            var rules = typeof(NetSystem).Assembly.GetType("PlanetJem.Multiplayer.NetCarRules");
            if (rules == null)
                return;
            var list = rules.GetProperty("AUCTION_CARS", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null);
            var add = list?.GetType().GetMethod("Add");
            if (add == null)
            {
                log.LogWarning("Some cars show as a stand-in to other players, the game's car list was not found");
                return;
            }
            (_list, _add) = (list, add);
            var added = 0;
            foreach (car_carOrigin.ChassisType chassis in Enum.GetValues(typeof(car_carOrigin.ChassisType)))
            {
                if (chassis != car_carOrigin.ChassisType.generic && chassis != car_carOrigin.ChassisType.null_type && (bool)add.Invoke(list, new object[] { chassis }))
                    added++;
            }
            log.LogInfo($"Car list: {added} more chassis shown to other players as they are, {list.GetType().GetProperty("Count")?.GetValue(list)} in all");
        }
        catch (Exception e)
        {
            log.LogWarning($"Some cars show as a stand-in to other players, opening the game's car list failed: {e.Message}");
        }
    }
}
#endif
