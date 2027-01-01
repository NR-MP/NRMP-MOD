#if GAME_ONLINE
using System.Collections.Generic;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using PlanetJem.Walk;

namespace NightRunnersMP;

// the game picks who you are on foot, this swaps in the player's own pick. the game builds and sends it like its own
internal static class CharacterPick
{
    public const int GamePick = -1;

    public static ConfigEntry<int> Crew;
    public static ConfigEntry<int> Index;
    private static ManualLogSource _log;
    public static readonly List<(int Crew, int Index, string CrewName, string Name)> Options = new();

    public static bool Picked => Index.Value >= 0;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        harmony.Patch(AccessTools.Method(typeof(AvatarSettings), nameof(AvatarSettings.PickLocal)), postfix: new HarmonyMethod(typeof(CharacterPick), nameof(Swap)));
    }

    private static void Swap(AvatarSettings __instance, ref AvatarModelId __result)
    {
        Learn(__instance);
        if (!Picked)
            return;
        var pick = new AvatarModelId { Crew = (byte)Crew.Value, Index = (byte)Index.Value };
        if (!__instance.IsKnown(pick))
        {
            _log.LogWarning($"Character: the game has no crew {pick.Crew} model {pick.Index}, staying with its pick");
            return;
        }
        if (pick != __result)
            _log.LogInfo($"Character: on foot as crew {pick.Crew} model {pick.Index}, the game picked crew {__result.Crew} model {__result.Index}");
        __result = pick;
    }

    // the settings are only loaded while a body is, so the list is kept from the first pick
    public static AvatarSettings Settings;

    private static void Learn(AvatarSettings settings)
    {
        Settings = settings;
        if (Options.Count > 0)
            return;
        var crews = settings.crews_;
        for (var c = 0; crews != null && c < crews.Count; c++)
        {
            var prefabs = crews[c]?.Prefabs;
            var name = PlanetJem.Localization.Locale.GetCrewName(crews[c].Crew);
            var number = 0;
            for (var i = 0; prefabs != null && i < prefabs.Count; i++)
            {
                if (!AvatarSettings.IsSet(prefabs[i]))
                    continue;
                Options.Add(((int)crews[c].Crew, i, name, $"{name} {++number}"));
            }
        }
        _log.LogInfo($"Character: the game has {Options.Count} to pick from");
    }

    public static void Set(int crew, int index, string name)
    {
        Crew.Value = crew;
        Index.Value = index;
        _log.LogInfo(Picked ? $"Character: picked {name}, crew {crew} model {index}" : "Character: back to the game's pick");
        var body = WalkBody.Current;
        // the game picks again when this no longer matches
        if (body != null)
            body.pickedOnline_ = !body.pickedOnline_;
    }
}
#endif
