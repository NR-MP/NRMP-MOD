using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using NightRunnersMP.Shared;

namespace NightRunnersMP;

[BepInPlugin(Guid, Name, SemVer)]
public class Plugin : BasePlugin
{
    public const string Guid = "com.nightrunners.multiplayer";
    public const string Name = "Night Runners Multiplayer";
    public const string Version = "0.3.1";
    // bepinex wants plain semver, the b doesn't parse
    public const string SemVer = "0.3.1";

#if GAME_ONLINE
    public static ConfigEntry<bool> NativePage;
    public static ConfigEntry<bool> Leaderboards;
    public static ConfigEntry<bool> GameChat;
#endif
    private static ConfigEntry<string> _host;
    private static ConfigEntry<int> _port;
    private static ConfigEntry<string> _joinKey;
    private static ConfigEntry<string> _rules;

    // the rules of one server at a time, as "host:port version"
    public static ushort RulesAgreed(string server)
    {
        var parts = _rules.Value.Split(' ');
        return parts.Length == 2 && parts[0] == server && ushort.TryParse(parts[1], out var version) ? version : (ushort)0;
    }

    public static void AgreeRules(string server, ushort version) => _rules.Value = $"{server} {version}";

    public static void SaveServer(string host, int port, string key)
    {
        _host.Value = NetBehaviour.Host = host;
        _port.Value = NetBehaviour.Port = port;
        _joinKey.Value = NetBehaviour.JoinKey = key;
    }

    public override void Load()
    {
        NetBehaviour.Log = Log;
        _host = Config.Bind("Server", "Host", "127.0.0.1", "Last server you joined. Pick one in the game at the garage tv.");
        _port = Config.Bind("Server", "Port", Protocol.DefaultPort, "Server UDP port.");
        _joinKey = Config.Bind("Server", "JoinKey", "", "Password for that server, if it has one.");
        _rules = Config.Bind("Server", "RulesAgreed", "", "The server rules you agreed to last, so you aren't asked again.");
        NetBehaviour.Host = _host.Value;
        NetBehaviour.Port = _port.Value;
        NetBehaviour.JoinKey = _joinKey.Value;

        NetBehaviour.SpawnRealCars = Config.Bind("Player", "SpawnRealCars", true, "Show other players as real cars instead of boxes.").Value;

#if GAME_ONLINE
        NativePage = Config.Bind("Player", "GameOnlinePage", true, "The game's own ONLINE page runs on NRMP's rooms, players, friends and rank once you're on a server. Off brings back the plain NRMP lists.");
        CrewScreen.Enabled = Config.Bind("Crews", "GameCrewPage", true, "On a server the pause menu's CREW RANKING shows the server's player crews. Off brings back the game's own.");
        Leaderboards = Config.Bind("Leaderboards", "Enabled", true, "Time trial records come from the server you play on, and the pause menu gets a LEADERBOARDS page there.");
        GameChat = Config.Bind("Player", "GameChatWindow", false, "The game's own chat window instead of NRMP's chat box.");
        FreeWalk.Enabled = Config.Bind("Player", "FreeWalk", true, "Get out of the car on the road and walk. Stop, switch the engine off, then the interact key.");
        CharacterPick.Crew = Config.Bind("Player", "OnFootCrew", 0, "Goes with OnFootModel.");
        CharacterPick.Index = Config.Bind("Player", "OnFootModel", CharacterPick.GamePick, "Who you are on foot, -1 lets the game pick. Set in the game's pause menu, WARDROBE.");
        GameHooks.NrmpTags = Config.Bind("Player", "NrmpNameTags", true, "NRMP's name tags with the profile picture over other players, in place of the game's name plate. The game's own switch for player names hides them too.");
        Bets.WatchEnabled = Config.Bind("Spectate", "Enabled", true, "Watch other players' races from the ONLINE page, Races.").Value;
        Bets.Enabled = Config.Bind("Betting", "Enabled", true, "Bet in-game money on other players' races, on servers that take bets.").Value;
        ModdedCars.StandIns = Config.Bind("Player", "ModdedCarStandIn", true, "Another player's car that comes from a mod you don't have shows as a stock S15.");
        NetBehaviour.GameCars = Config.Bind("Player", "GameCars", true, "Other 3.4.6 players' cars run on the game's own online car code: real physics up close, proper hits and ghosting.").Value;
        CarJumps.CatchUp = Config.Bind("Player", "RailCatchUp", true, "Another player's car that catches a rail on your screen slides back to where its driver is, instead of falling behind and jumping ahead.").Value;
        CarJumps.KeepHeading = Config.Bind("Player", "KeepHeading", true, "Another player's car that swings away from where its driver points it gets turned back, instead of spinning all the way round.").Value;
        CarJumps.Glide = Config.Bind("Player", "SmoothHandOver", true, "Another player's car glides over when it comes close enough to become a real body and when it leaves again, instead of jumping.").Value;
#endif
        NetBehaviour.PredictCars = Config.Bind("Player", "PredictCars", false, "Draw other players' cars where they are now instead of a moment ago. Jerky in busy lobbies.").Value;

        NetBehaviour.SkipIntro = Config.Bind("Player", "SkipIntro", true, "Skip the intro video at startup.").Value;

        NetBehaviour.PlayerCollisions = Config.Bind("Player", "PlayerCollisions", false, "Other players' cars are solid. Set in the game under F7, Settings.");

        Traffic.Off = Config.Bind("Player", "TrafficOff", false, "No traffic on your screen, others still have theirs. Set in the game under F7, Settings.");

        CarSignals.HornKey = Config.Bind("Player", "HornKey", UnityEngine.KeyCode.H, "Hold to honk, everyone near you hears it.");

        Characters.Crew = Config.Bind("Player", "CharacterCrew", 0, "Goes with Character.");
        Characters.Id = Config.Bind("Player", "Character", "", "Who other players see when you're on foot, empty is random. Set in the game under F7, Character.");

        RemoteBuilds.Enabled = Config.Bind("Player", "FitPlayersParts", true, "Fit other players' parts to their cars.").Value;

        NetBehaviour.SpawnStop = Config.Bind("Player", "SpawnStop", GodConstant.MeetSpots_All.MH_IKAHO_PA,
            "Parking stop to start at when choosing Multiplayer.").Value;

        if (Config.Bind("Player", "CheckForUpdates", true, "Ask GitHub at startup if a newer NRMP is out. It only tells you, nothing gets downloaded.").Value)
            UpdateCheck.Start();

        var harmony = new Harmony(Guid);
        Loading.Install(harmony);
        OriginGuard.Install(harmony);
        RemoteLights.Install(harmony);
        ResetGuard.Install(harmony, Log);
#if URP
        MapSky.Install(harmony);
#if GAME_ONLINE
        OnlineScreen.Install(harmony, Log);
        CrewBattle.Enabled = Config.Bind("Crews", "Battles", true, "Crew battles against other crews. Off means your crew can't pick you as a driver.").Value;
        CrewScreen.Install(harmony, Log);
        CrewBattle.Install(harmony, Log);
        PhoneGamble.Install(harmony, Log);
        RaceRank.Install(harmony, Config, Log);
        CharacterPick.Install(harmony, Log);
        Wardrobe.Install(Config, Log);
        Poses.Install(Config, Log);
        PhonePose.Install(harmony, Log);
        PhotoLive.Install(harmony, Log);
        Driver.Install(Config, Log);
        GpsSticker.Install(harmony, Config, Log);
        CarJumps.Install(harmony, Log);
        CarRevs.Install(harmony, Log);
        CarRules.Open(Log);
        ModdedCars.Install(harmony, Log);
        OnlineOptions.Install(harmony, Config, Log);
        GameHooks.Install(harmony, Log);
        GamePage.Install(harmony, Log);
        Presence.Install(harmony, Config, Log);
        GameTrials.Install(Log, GameHooks.NativeCode);
        BoardScreen.Install(harmony, Log);
        MapScreen.Install(harmony, Config, Log);
        MapGps.Install(harmony, Log);
        MapGarages.Install(harmony, Log);
        PauseScroll.Install(harmony, Log);
        WardrobeScreen.Install(harmony, Log);
        CarScreen.Install(harmony, Log);
        FreeCars.Install(harmony, Log);
        DriftScore.Install(Config);
        Ride.Install(Config);
        CrashTrace.Install(BepInEx.Paths.BepInExRootPath);
        try
        {
            GameSmoother.SelfTest(Log);
        }
        catch (System.Exception e)
        {
            Log.LogError($"Smooth test: {e}");
        }
#endif
#endif

        AddComponent<NetBehaviour>();
        Log.LogInfo($"NRMP {Version} build {typeof(Plugin).Module.ModuleVersionId.ToString("N").Substring(0, 8)}, last server {NetBehaviour.Host}:{NetBehaviour.Port}, password {(NetBehaviour.JoinKey.Length > 0 ? "set" : "not set")}");
    }
}
