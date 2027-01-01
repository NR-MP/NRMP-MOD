#if GAME_ONLINE
using System;
using System.Globalization;
using BepInEx.Configuration;
using BepInEx.Logging;
using Discord.Sdk;
using HarmonyLib;
using PlanetJem.Core;
using PlanetJem.Discord;
using PlanetJem.Multiplayer;
using UnityEngine;

namespace NightRunnersMP;

// the game's own Discord status, fed with the NRMP room
internal static class Presence
{
    public const string DefaultApplication = "";

    private const string Logo = "nrmp";
    private const string LogoText = "NRMP";
    private const string HubCode = "HUB";
    private const string SecretPrefix = "nrmp1:";
    private const float JoinSeconds = 90f;
    private const float LookSeconds = 1f;

    private static ManualLogSource _log;
    private static ulong _application;
    private static bool _on;
    private static bool _join;
    private static bool _asking;
    private static string _party;
    private static string _said;
    private static bool? _lastResult;
    private static string _joinHost;
    private static int _joinPort;
    private static string _joinCode;
    private static float _joinUntil;
    private static bool _joinSent;
    private static float _nextLook;

    public static bool Asking => _asking;

    private static OnlineScreen.Host Host => OnlineScreen.Hooks;

    public static void Install(Harmony harmony, ConfigFile config, ManualLogSource log)
    {
        _log = log;
        _on = config.Bind("Discord", "Enabled", true, "The game's Discord status also shows how many players are in your room on an NRMP server.").Value;
        // not ApplicationId: configs written by the first build hold NRMP's own application under that name
        var id = config.Bind("Discord", "Application", DefaultApplication, "Another Discord application to show the status under, with its own name and pictures. Empty keeps the game's own.").Value;
        _join = config.Bind("Discord", "Join", true, "Friends on Discord can ask to join your room, unless the room is private or the server has a password.").Value;
        if (!_on)
        {
            log.LogInfo("Discord status: switched off, the game's own status stays as it is");
            return;
        }
        if (!ulong.TryParse(id.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _application))
            _application = 0;

        var rpc = typeof(DiscordRPC);
        var me = typeof(Presence);
        if (_application != 0)
        {
            harmony.Patch(AccessTools.Method(rpc, nameof(DiscordRPC.StartPresence)), new HarmonyMethod(me, nameof(Starting)));
            harmony.Patch(AccessTools.Method(rpc, "ApplyAssets"), new HarmonyMethod(me, nameof(Picture)));
        }
        harmony.Patch(AccessTools.Method(rpc, "UpdateParty"), new HarmonyMethod(me, nameof(PartyAsked)), finalizer: new HarmonyMethod(me, nameof(PartyDone)));
        harmony.Patch(AccessTools.Method(rpc, nameof(DiscordRPC.SetPresence)), new HarmonyMethod(me, nameof(Said)));
        harmony.Patch(AccessTools.Method(rpc, "OnRichPresenceUpdated"), new HarmonyMethod(me, nameof(Updated)));
        var net = typeof(NetSystem);
        harmony.Patch(AccessTools.PropertyGetter(net, nameof(NetSystem.OnlineRoomId)), new HarmonyMethod(me, nameof(OnlineRoomId)));
        harmony.Patch(AccessTools.PropertyGetter(net, nameof(NetSystem.OnlineRoomPlayers)), new HarmonyMethod(me, nameof(OnlineRoomPlayers)));
        harmony.Patch(AccessTools.Method(typeof(NetInvites), nameof(NetInvites.SecretFor)), new HarmonyMethod(me, nameof(SecretFor)));
        harmony.Patch(AccessTools.Method(typeof(Activity), nameof(Activity.SetSecrets)), new HarmonyMethod(me, nameof(Secrets)));
        harmony.Patch(AccessTools.Method(typeof(NetInvites), nameof(NetInvites.Accept)), new HarmonyMethod(me, nameof(Accept)));
        log.LogInfo($"Discord status: {(_application == 0 ? "the game's own application" : $"application {_application}")}, join requests {(_join ? "on" : "off")}");
    }

    public static string RoomCode(string code) => _asking && code.Length == 0 ? HubCode : code;

    public static void Tick()
    {
        if (!_on || Time.unscaledTime < _nextLook)
            return;
        _nextLook = Time.unscaledTime + LookSeconds;
        try
        {
            Swap();
            Join();
        }
        catch (Exception e)
        {
            _log.LogError($"Discord status: {e}");
        }
    }

    // the game may have started its status under its own application before the mod's hooks were in
    private static void Swap()
    {
        if (_application == 0 || !GameMaster.Exists)
            return;
        var rpc = GameMaster.Discord;
        if (rpc == null || rpc.client_ == null || rpc.applicationId_ == _application)
            return;
        var cached = rpc.hasCachedPresence_;
        var (details, state, text, image) = (rpc.cachedDetails_, rpc.cachedState_, rpc.cachedLargeText_, rpc.cachedLargeImage_);
        rpc.StopPresence();
        rpc.StartPresence();
        if (cached)
            rpc.SetPresenceWithCache(details, state, text, image);
        _log.LogInfo($"Discord status: restarted under the NRMP application{(cached ? $", \"{details}\"" : "")}");
    }

    private static void Starting(DiscordRPC __instance)
    {
        if (__instance.applicationId_ == _application)
            return;
        _log.LogInfo($"Discord status: the game's application {__instance.applicationId_} makes way for NRMP's");
        __instance.applicationId_ = _application;
        __instance.steamAppId_ = 0;
    }

    private static void PartyAsked() => _asking = GamePage.InRoom;

    private static void PartyDone(DiscordRPC __instance)
    {
        _asking = false;
        var party = __instance.partyId_ == null ? null : $"{__instance.partyId_}, {__instance.partySize_} of {__instance.partyMax_}{(__instance.partyPrivate_ ? ", private" : "")}";
        if (party == _party)
            return;
        _party = party;
        _log.LogInfo(party == null ? "Discord status: no room shown" : $"Discord status: room {party}");
    }

    private static void Said(string details, string state, string largeImage)
    {
        var said = $"\"{details}\", \"{state}\", picture {(!string.IsNullOrEmpty(largeImage) ? largeImage : _application == 0 ? "none" : Logo)}";
        if (said == _said)
            return;
        _said = said;
        _log.LogInfo($"Discord status: {said}");
    }

    private static void Picture(ref string largeImage, ref string largeText)
    {
        if (!string.IsNullOrEmpty(largeImage))
            return;
        largeImage = Logo;
        if (string.IsNullOrEmpty(largeText))
            largeText = LogoText;
    }

    private static void Updated(ClientResult result)
    {
        var fine = result != null && result.Successful();
        if (_lastResult == fine)
            return;
        _lastResult = fine;
        if (fine)
            _log.LogInfo("Discord status: Discord took it");
        else
            _log.LogWarning($"Discord status: Discord refused it, {result?.ToString() ?? "no reason given"}");
    }

    private static bool OnlineRoomId(ref string __result)
    {
        if (!GamePage.Live)
            return true;
        __result = GamePage.InRoom ? $"nrmp:{NetBehaviour.Host}:{NetBehaviour.Port}:{Host.Rooms.Room.Code}" : null;
        return false;
    }

    private static bool OnlineRoomPlayers(ref int __result)
    {
        if (!GamePage.Live)
            return true;
        __result = GamePage.InRoom ? Host.Rooms.Room.Members.Count : 0;
        return false;
    }

    private static bool Joinable => _join && !NetBehaviour.LocalHost && NetBehaviour.JoinKey.Length == 0;

    private static bool SecretFor(string code, ref string __result)
    {
        if (!GamePage.Live)
            return true;
        __result = $"{SecretPrefix}{NetBehaviour.Host}:{NetBehaviour.Port}:{(code == HubCode ? "" : code)}";
        return false;
    }

    // the game always hands Discord a join secret. a room nobody can walk into goes without, which leaves the button off the card
    private static void Secrets(ref ActivitySecrets value)
    {
        if (_asking && !Joinable)
            value = null;
    }

    private static bool Accept(string secret, ref bool __result)
    {
        __result = false;
        if (secret == null || !secret.StartsWith(SecretPrefix, StringComparison.Ordinal))
        {
            // an invite to the official online would pull the player out of the NRMP room and lead nowhere
            if (Host == null || !Host.IsOnline())
                return true;
            _log.LogInfo("Discord status: an invite to the game's own online was left alone, you're on an NRMP server");
            return false;
        }
        // host:port:code, the host may hold colons of its own
        var rest = secret.Substring(SecretPrefix.Length);
        var codeAt = rest.LastIndexOf(':');
        var portAt = codeAt > 0 ? rest.LastIndexOf(':', codeAt - 1) : -1;
        if (!_join || portAt <= 0 || !int.TryParse(rest.Substring(portAt + 1, codeAt - portAt - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is <= 0 or > 65535)
        {
            _log.LogWarning("Discord status: a join from Discord could not be read or joins are off");
            return false;
        }
        _joinHost = rest.Substring(0, portAt);
        _joinPort = port;
        _joinCode = rest.Substring(codeAt + 1);
        _joinUntil = Time.unscaledTime + JoinSeconds;
        _joinSent = false;
        _log.LogInfo($"Discord status: join from Discord, {_joinHost}:{_joinPort} room {(_joinCode.Length == 0 ? HubCode : _joinCode)}");
        __result = true;
        return false;
    }

    private static void Join()
    {
        if (_joinHost == null)
            return;
        if (Time.unscaledTime > _joinUntil)
        {
            _log.LogWarning("Discord status: the join from Discord ran out of time");
            _joinHost = null;
            return;
        }
        if (Host == null || !InGame())
            return;
        var there = string.Equals(NetBehaviour.Host, _joinHost, StringComparison.OrdinalIgnoreCase) && NetBehaviour.Port == _joinPort;
        if (!there || !Host.IsOnline())
        {
            if (_joinSent)
                return;
            _joinSent = true;
            Host.Join(_joinHost, _joinPort, "");
            return;
        }
        if (!Host.IsWelcomed())
            return;
        var room = Host.Rooms.Room;
        if (room == null || !Host.Rooms.InAnyRoom || room.Code != _joinCode)
            Host.Rooms.Join(_joinCode);
        _log.LogInfo("Discord status: on the server, room asked for");
        _joinHost = null;
    }

    private static bool InGame() =>
        UnityEngine.Object.FindObjectOfType<homegarageSpot>() != null || UnityEngine.Object.FindObjectOfType<drivingScene>() != null || UnityEngine.Object.FindObjectOfType<meetSpot>() != null;
}
#endif
