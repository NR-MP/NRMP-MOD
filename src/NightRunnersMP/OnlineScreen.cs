#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;
using NightRunnersMP.Shared;
using PlanetJem.Input;
using PlanetJem.UI.Hints;
using PlanetJem.UI.Pause;
using UnityEngine;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppList = Il2CppSystem.Collections.Generic;

namespace NightRunnersMP;

// the game's own ONLINE page in the pause menu, run by this mod: same screen, rows and dialogs, on NRMP servers.
// the game's page code is skipped whole, so nothing of its own network side starts from here
internal static partial class OnlineScreen
{
    private enum View { SignIn, Servers, Waiting, Rooms, Players }

    public sealed class Host
    {
        public Online Rooms;
        public ServerBrowser Browser;
        public Action<string, int, string> Join;
        public Action GoOffline;
        public Func<bool> IsOnline;
        public Func<bool> IsWelcomed;
        public Func<string> Status;
        public Func<bool> RulesAsked;
        public Func<bool> Outdated;
        public Action AgreeRules;
        public Func<List<(string Name, int Ping)>> Players;
        public Func<int, string> TeleportTo;
        public Bets Bets;
        public Func<byte, string> Watch;
        public Func<bool> Watching;
        public Func<byte> Watched;
        public Func<bool> SwitchSeat;
        public Action StopWatching;
        public Func<byte, int> PingOf;
    }

    private const int NameCell = 0;
    private const int ValueCell = 1;
    private const int MaxAddressLength = 64;
    private const int HintSize = 0x28;
    private static readonly InputActionId[] RoomActions = { InputActionId.NavActionX, InputActionId.NavActionY, InputActionId.NavActionZ, InputActionId.NavActionW, InputActionId.NavActionMenu };
    private static readonly InputActionId[] WardrobeActions = { InputActionId.NavActionZ, InputActionId.NavActionY, InputActionId.NavActionX };

    public static Host Hooks;
    private static ManualLogSource _log;
    private static PauseOnlinePage _page;
    private static bool _native;
    private static IntPtr _leaveLabel;

    private static IntPtr LeaveLabel
    {
        get
        {
            if (_leaveLabel == IntPtr.Zero)
            {
                _leaveLabel = IL2CPP.ManagedStringToIl2Cpp("Leave server");
                IL2CPP.il2cpp_gchandle_new(_leaveLabel, false);
            }
            return _leaveLabel;
        }
    }
    private static string _testKey;

    public static PauseOnlinePage Page => _page;
    public static bool Native => _native;
    public static string HintLabels { get; private set; } = "";

    // one press for the page, from a test
    public static void Press(string key) => _testKey = key;

    private static bool Take(string key)
    {
        if (_testKey != key)
            return false;
        _testKey = null;
        return true;
    }

    private static void PageDone() => ModSession.ForPage = false;

    private static void TestConfirm(ref bool __result) => __result |= Take("confirm");

    private static void TestBack(ref bool __result) => __result |= Take("back");

    private static void TestReleased(InputActionId action, ref bool __result)
    {
        if (_testKey != null)
            __result |= Take(action.ToString());
    }

    // the press that picked the server comes up on the page that opens next, with the first room under it
    private static void Carried(InputActionId action, ref bool __result)
    {
        if (!__result)
            return;
        var now = Time.unscaledTime;
        if (action == InputActionId.NavConfirm ? now < GamePage.QuietUntil : now < GamePage.DeafUntil && Array.IndexOf(RoomActions, action) >= 0)
        {
            _log.LogInfo($"Online page: {action} from picking the server came up, not passed on");
            __result = false;
        }
    }

    // the game's notice asks for bug reports to its developer, who has nothing to do with this
    private static bool NoRoomWarning(ref bool __result)
    {
        if (!_native)
            return true;
        __result = false;
        return false;
    }

    private static void TestVertical(ref int __result)
    {
        if (Take("down"))
            __result = 1;
        else if (Take("up"))
            __result = -1;
    }

    // where the game has its sign in and sign out button, NRMP leaves the server
    private static bool AskLeaveServer()
    {
        if (!_native)
            return true;
        CloseWarn();
        _warn = UIHints.OpenWarn("Leave this server?", true, false, Pack(Hint("Leave", InputActionId.NavConfirm, () =>
        {
            CloseWarn();
            Hooks.GoOffline();
        }), Hint("Cancel", InputActionId.NavCancel, CloseWarn)));
        return false;
    }

    private static unsafe void NativeHints(Il2CppList.List<UIHintAction> hints)
    {
        if (!_native || _page == null)
            return;
        try
        {
            var labels = new List<string>();
            var taken = new HashSet<int>();
            var data = *(IntPtr*)(hints.Pointer + 2 * IntPtr.Size) + 4 * IntPtr.Size;
            for (var i = 0; i < hints.Count; i++)
            {
                var hint = data + i * HintSize;
                if (_page.view_ == PauseOnlinePage.View.Rooms && *(int*)(hint + 0x8) == (int)InputActionId.NavActionW)
                    *(IntPtr*)hint = LeaveLabel;
                labels.Add(IL2CPP.Il2CppStringToManaged(*(IntPtr*)hint) ?? "");
                taken.Add(*(int*)(hint + 0x8));
            }
            if (_page.view_ is PauseOnlinePage.View.Rooms or PauseOnlinePage.View.Players)
            {
                foreach (var action in WardrobeActions)
                {
                    if (taken.Contains((int)action))
                        continue;
                    Add(hints, "Wardrobe", action, () => WardrobeScreen.Open(PauseController.Current));
                    labels.Add($"Wardrobe ({action})");
                    taken.Add((int)action);
                    break;
                }
            }
            if (_races && !taken.Contains((int)InputActionId.NavConfirm))
            {
                Add(hints, "Watch", InputActionId.NavConfirm, () => { });
                labels.Add("Watch");
            }
            HintLabels = string.Join(", ", labels);
        }
        catch (Exception e)
        {
            _log.LogError($"Online page: {e}");
        }
    }
    private static View _view;
    private static int _focus;
    private static int _shownRows = -1;
    private static string _shownKey;
    private static Il2CppSystem.IDisposable _warn;
    private static string _note;
    private static UIWarnText _field;
    private static UIWarnChoice _access;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        var page = typeof(PauseOnlinePage);
        harmony.Patch(AccessTools.Method(page, nameof(PauseOnlinePage.Enter)), new HarmonyMethod(typeof(OnlineScreen), nameof(Enter)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseOnlinePage.Exit)), new HarmonyMethod(typeof(OnlineScreen), nameof(Exit)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseOnlinePage.Tick)), new HarmonyMethod(typeof(OnlineScreen), nameof(Tick)), new HarmonyMethod(typeof(OnlineScreen), nameof(PageDone)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseOnlinePage.Enter)), postfix: new HarmonyMethod(typeof(OnlineScreen), nameof(PageDone)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseOnlinePage.Tick)), postfix: new HarmonyMethod(typeof(OnlineScreen), nameof(RacesAfter)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseOnlinePage.CollectHints)), new HarmonyMethod(typeof(OnlineScreen), nameof(CollectHints)));
        harmony.Patch(AccessTools.Method(typeof(PauseOnlineItem), nameof(PauseOnlineItem.IsVisible)), new HarmonyMethod(typeof(OnlineScreen), nameof(Allow)));
        harmony.Patch(AccessTools.Method(typeof(PauseOnlineItem), nameof(PauseOnlineItem.IsAllowed)), new HarmonyMethod(typeof(OnlineScreen), nameof(Allow)));
        // the mod never talks to the game's own online service
        var net = typeof(PlanetJem.Multiplayer.NetSystem);
        harmony.Patch(AccessTools.Method(net, "StartSignIn"), new HarmonyMethod(typeof(OnlineScreen), nameof(Refuse)));
        foreach (var name in new[] { "RefreshTerms", "FetchTerms" })
            harmony.Patch(AccessTools.Method(net, name), new HarmonyMethod(typeof(OnlineScreen), nameof(Skip)));
        harmony.Patch(AccessTools.Method(page, nameof(PauseOnlinePage.CollectHints)), postfix: new HarmonyMethod(typeof(OnlineScreen), nameof(NativeHints)));
        var nav = typeof(PauseNavInput);
        harmony.Patch(AccessTools.PropertyGetter(nav, nameof(PauseNavInput.Confirm)), postfix: new HarmonyMethod(typeof(OnlineScreen), nameof(TestConfirm)));
        harmony.Patch(AccessTools.PropertyGetter(nav, nameof(PauseNavInput.Back)), postfix: new HarmonyMethod(typeof(OnlineScreen), nameof(TestBack)));
        harmony.Patch(AccessTools.Method(nav, nameof(PauseNavInput.Vertical)), postfix: new HarmonyMethod(typeof(OnlineScreen), nameof(TestVertical)));
        harmony.Patch(AccessTools.Method(typeof(GameInput), nameof(GameInput.Released)), postfix: new HarmonyMethod(typeof(OnlineScreen), nameof(TestReleased)));
        harmony.Patch(AccessTools.Method(typeof(GameInput), nameof(GameInput.Pressed)), postfix: new HarmonyMethod(typeof(OnlineScreen), nameof(TestReleased)));
        harmony.Patch(AccessTools.Method(typeof(GameInput), nameof(GameInput.Released)), postfix: new HarmonyMethod(typeof(OnlineScreen), nameof(Carried)) { priority = Priority.Last });
        harmony.Patch(AccessTools.Method(page, "TryShowRoomWarning"), new HarmonyMethod(typeof(OnlineScreen), nameof(NoRoomWarning)));
        harmony.Patch(AccessTools.Method(page, "StartSignIn"), new HarmonyMethod(typeof(OnlineScreen), nameof(AskLeaveServer)));
        harmony.Patch(AccessTools.Method(page, "AskSignOut"), new HarmonyMethod(typeof(OnlineScreen), nameof(AskLeaveServer)));
    }

    private static bool Refuse(ref bool __result)
    {
        __result = false;
        return false;
    }

    private static bool Skip() => false;

    private static float _testAt = -1f;
    private static bool _testJoined;

    // NRMP_TEST_ONLINE=1 opens the page by itself a while after the garage loads
    public static void TestTick()
    {
        // NRMP_TEST_JOIN=host:port:password goes online by itself once the garage is up
        if (!_testJoined && Hooks != null && Environment.GetEnvironmentVariable("NRMP_TEST_JOIN") is { Length: > 0 } join
            && GodConstant.Instance is { } loaded && loaded.scene_currentType == GodConstant.Scene_currentType.GARAGE)
        {
            _testJoined = true;
            var parts = join.Split(':');
            _log.LogInfo($"Online page: test join {parts[0]}:{parts[1]}");
            Hooks.Join(parts[0], int.Parse(parts[1]), parts.Length > 2 ? parts[2] : "");
        }
        if (_testAt < -1.5f || Environment.GetEnvironmentVariable("NRMP_TEST_ONLINE") != "1")
            return;
        var god = GodConstant.Instance;
        if (god == null || god.scene_currentType != GodConstant.Scene_currentType.GARAGE)
            return;
        if (_testAt < 0f)
            _testAt = Time.unscaledTime + 25f;
        if (Time.unscaledTime < _testAt)
            return;
        _testAt = -2f;
        _log.LogInfo("Online page: test open");
        PauseOpener.RequestOnlineFriends();
    }

    private static bool Allow(ref bool __result)
    {
        __result = true;
        return false;
    }

    private static bool Enter(PauseOnlinePage __instance, PauseController pause, ref bool __result)
    {
        __result = false;
        if (Hooks == null)
            return false;
        if (GamePage.Live)
        {
            _log.LogInfo("Online page: enter, the game's own page on this server's data");
            _page = __instance;
            _native = true;
            CloseWarn();
            // the garage tv asks for a quick join, which picks or makes a room without asking
            PauseOnlinePage.ForgetQuickJoin();
            // the server list switches the canvas off when it closes, the game's own page only switches the object on
            if (__instance.canvas_ != null)
                __instance.canvas_.enabled = true;
            ModSession.ForPage = true;
            return true;
        }
        _native = false;
        try
        {
            _log.LogInfo("Online page: enter");
            // or the game's own page acts on it whenever it opens next
            PauseOnlinePage.ForgetQuickJoin();
            _page = __instance;
            __instance.pause_ = pause;
            __instance.ReadLayout();
            __instance.canvas_.gameObject.SetActive(true);
            __instance.canvas_.enabled = true;
            __instance.ShowTabs(false);
            __instance.SetRankShown(false);
            _shownRows = -1;
            _shownKey = null;
            _focus = 0;
            Switch(Hooks.IsWelcomed() ? Hooks.Rooms.InOwnRoom ? View.Players : View.Rooms : Hooks.IsOnline() ? View.Waiting : SignInFirst ? View.SignIn : View.Servers);
            __result = true;
            _log.LogInfo("Online page: entered");
        }
        catch (Exception e)
        {
            _log.LogError($"Online page: {e}");
        }
        return false;
    }

    private static bool Exit(PauseOnlinePage __instance)
    {
        if (_native)
        {
            _log.LogInfo("Online page: exit");
            CloseWarn();
            _races = false;
            _native = false;
            _page = null;
            return true;
        }
        CloseWarn();
        try
        {
            __instance.canvas_.enabled = false;
        }
        catch (Exception e)
        {
            _log.LogError($"Online page: {e}");
        }
        _page = null;
        return false;
    }

    private static void Switch(View view)
    {
        _log.LogInfo($"Online page: view {view}");
        _view = view;
        _note = null;
        _focus = 0;
        _shownRows = -1;
        _shownKey = null;
        if (view == View.SignIn)
            _signInSince = Time.unscaledTime;
        if (view == View.Servers)
            Hooks.Browser.Refresh();
        if (view == View.Rooms)
            Hooks.Rooms.RefreshList(Time.unscaledTime, true);
    }

    private static bool Tick(PauseOnlinePage __instance)
    {
        if (Hooks == null || _page == null)
            return false;
        if (_native && GamePage.Live)
        {
            // a second press right behind the one that picked the server is the same click, not a room picked
            if (Time.unscaledTime >= GamePage.DeafUntil && Time.unscaledTime < GamePage.QuietUntil && GameInput.Pressed(InputActionId.NavConfirm))
                GamePage.QuietUntil = 0f;
            ModSession.ForPage = true;
            if (Hooks.Rooms.GuestReason.Length > 0 && _warn == null && Time.unscaledTime >= GamePage.QuietUntil)
            {
                var text = Hooks.Rooms.GuestReason;
                Hooks.Rooms.GuestReason = "";
                _warn = UIHints.OpenWarn(text, true, false, Pack(Hint("OK", InputActionId.NavConfirm, CloseWarn)));
            }
            return RacesTick(__instance);
        }
        try
        {
            if (_native != GamePage.Live)
            {
                // the server came or went while the page was open
                _log.LogInfo($"Online page: {(GamePage.Live ? "on a server now" : "off the server")}, starting the page again");
                GamePage.QuietUntil = Time.unscaledTime + GamePage.QuietSeconds;
                GamePage.DeafUntil = Time.unscaledTime + GamePage.DeafSeconds;
                var pause = __instance.pause_;
                __instance.Exit();
                __instance.Enter(pause);
                if (__instance.quickJoinRooms_ >= 0)
                {
                    _log.LogInfo("Online page: the game's quick join dropped, the room window stays");
                    __instance.quickJoinRooms_ = -1;
                }
                // fresh on a server there is a room to pick first, whatever tab the page was asked for
                if (GamePage.Live && !Hooks.Rooms.InAnyRoom && __instance.tab_ != PauseOnlinePage.RoomTab.Rooms)
                {
                    __instance.tab_ = PauseOnlinePage.RoomTab.Rooms;
                    __instance.ShowTab(PlanetJem.Core.GameMaster.Net);
                }
                return false;
            }
            Run(__instance);
        }
        catch (Exception e)
        {
            _log.LogError($"Online page: {e}");
        }
        return false;
    }

    private static void Run(PauseOnlinePage page)
    {
        var welcomed = Hooks.IsWelcomed();
        var online = Hooks.IsOnline();
        // the connection moves the page along by itself
        var offline = SignInFirst ? View.SignIn : View.Servers;
        if (!online && _view != offline)
            Switch(offline);
        else if (online && !welcomed && _view != View.Waiting)
            Switch(View.Waiting);
        else if (welcomed && _view is View.SignIn or View.Servers or View.Waiting)
            Switch(View.Rooms);

        var rows = Rows();
        var key = string.Join("\n", rows.Select(r => r.Name + "\t" + r.Value)) + (rows.Count == 0 ? Empty() : "");
        if (rows.Count != _shownRows || key != _shownKey)
        {
            _shownRows = rows.Count;
            _shownKey = key;
            _focus = Mathf.Clamp(_focus, 0, Math.Max(0, rows.Count - 1));
            _log.LogInfo($"Online page: draw {_view}, {rows.Count} rows");
            page.SetTitle(Title() ?? "");
            page.SetHeader(_view == View.SignIn ? "" : _view == View.Players ? "PLAYER" : _view == View.Rooms ? "ROOM" : "SERVER", _view == View.SignIn ? "" : _view == View.Players ? "PING" : "PLAYERS");
            page.list_.Build(rows.Count, true);
            for (var i = 0; i < rows.Count; i++)
            {
                var row = page.list_.GetRow(i);
                row.SetText(NameCell, rows[i].Name ?? "");
                row.SetText(ValueCell, rows[i].Value ?? "");
                row.SetFocused(i == _focus);
            }
            page.SetStatus(rows.Count == 0 ? Empty() ?? "" : "");
            _log.LogInfo("Online page: drawn");
        }
        if (_warn != null || rows.Count == 0)
            return;
        var repeat = page.vertical_;
        var step = PauseNavInput.Vertical(ref repeat);
        page.vertical_ = repeat;
        if (step == 0)
            return;
        var next = Mathf.Clamp(_focus + step, 0, rows.Count - 1);
        if (next == _focus)
            return;
        page.list_.GetRow(_focus).SetFocused(false);
        _focus = next;
        page.list_.GetRow(_focus).SetFocused(true);
        page.list_.Reveal(_focus);
    }

    private static string Title() => _view switch
    {
        View.SignIn => "NRMP ACCOUNT",
        View.Servers => "NRMP SERVERS",
        View.Waiting => "CONNECTING",
        View.Players => Hooks.Rooms.InOwnRoom ? Hooks.Rooms.Room.Name.ToUpperInvariant() : "HUB",
        _ => Hooks.Rooms.InOwnRoom ? $"IN {Hooks.Rooms.Room.Name.ToUpperInvariant()}  {Hooks.Rooms.Room.Code}" : "ROOMS",
    };

    private static string Empty() => _view switch
    {
        View.SignIn => SignInText(),
        View.Servers => Hooks.Browser.Status.Length > 0 ? Hooks.Browser.Status : "Looking for servers",
        View.Waiting => _note ?? Hooks.Status(),
        View.Players => "Nobody else is here",
        _ => "Looking for rooms",
    };

    private static List<(string Name, string Value)> Rows()
    {
        var rows = new List<(string, string)>();
        switch (_view)
        {
            case View.Servers:
                Hooks.Browser.Tick();
                foreach (var row in Hooks.Browser.Rows)
                    rows.Add((row.Server.Password ? $"{row.Server.Name} (locked)" : row.Server.Name,
                        !NetBehaviour.CanJoin(row.Server) ? "other version" : row.Old && !row.Heard ? "last known" : $"{row.Server.Players}/{row.Server.Max}"));
                break;
            case View.Rooms:
                Hooks.Rooms.RefreshList(Time.unscaledTime);
                foreach (var room in Hooks.Rooms.Listed)
                    rows.Add((room.Friends > 0 ? $"{room.Name} *" : room.Name, $"{room.Players}/{room.Max}"));
                break;
            case View.Players:
                foreach (var (name, ping) in Hooks.Players())
                    rows.Add((name, ping >= 0 ? ping.ToString() : "-"));
                break;
        }
        return rows;
    }

    private static bool CollectHints(Il2CppList.List<UIHintAction> hints, ref bool __result)
    {
        __result = true;
        if (Hooks == null || _page == null)
            return false;
        if (_native)
            return true;
        try
        {
            Add(hints, "Back", InputActionId.NavCancel, () => _page.pause_.Back());
            switch (_view)
            {
                case View.SignIn:
                    SignInHints(hints);
                    break;
                case View.Servers:
                    Add(hints, "Join", InputActionId.NavConfirm, JoinServer);
                    Add(hints, "Address", InputActionId.NavActionX, AskAddress);
                    Add(hints, "Refresh", InputActionId.NavActionY, () => Hooks.Browser.Refresh());
                    if (!Account.SignedIn)
                        Add(hints, "Sign in", InputActionId.NavActionZ, () => _guest = false);
                    break;
                case View.Waiting:
                    if (Hooks.RulesAsked())
                        Add(hints, "Agree", InputActionId.NavConfirm, Hooks.AgreeRules);
                    if (Hooks.Outdated())
                        Add(hints, "Get update", InputActionId.NavConfirm, () => Account.OpenBrowser("https://" + UpdateCheck.Page));
                    else if (!Account.SignedIn && !Account.Linking)
                        Add(hints, "Sign in", InputActionId.NavActionX, () => Account.Link(Note));
                    Add(hints, "Cancel", InputActionId.NavActionW, Hooks.GoOffline);
                    break;
                case View.Rooms:
                    Add(hints, "Join", InputActionId.NavConfirm, JoinRoom);
                    Add(hints, "Create", InputActionId.NavActionX, AskCreate);
                    Add(hints, "Code", InputActionId.NavActionY, AskCode);
                    Add(hints, "Players", InputActionId.NavNext, () => Switch(View.Players));
                    Add(hints, Account.SignedIn ? "Sign out" : "Sign in", InputActionId.NavActionZ, () =>
                    {
                        if (Account.SignedIn)
                            Account.Forget(Note);
                        else
                            Account.Link(Note);
                    });
                    Add(hints, "Leave server", InputActionId.NavActionW, Hooks.GoOffline);
                    break;
                case View.Players:
                    Add(hints, "Rooms", InputActionId.NavPrev, () => Switch(View.Rooms));
                    Add(hints, "Teleport", InputActionId.NavConfirm, () => Note(Hooks.TeleportTo(_focus)));
                    if (Hooks.Rooms.InOwnRoom)
                        Add(hints, "Leave room", InputActionId.NavActionX, () => Hooks.Rooms.Join(""));
                    break;
            }
        }
        catch (Exception e)
        {
            _log.LogError($"Online page: {e}");
        }
        return false;
    }

    private static void Add(Il2CppList.List<UIHintAction> hints, string label, InputActionId action, Action run) => Append(hints, Hint(label, action, run));

    internal static UIHintAction Hint(string label, InputActionId action, Action run) =>
        new(label, action, (Il2CppSystem.Action)(Action)(() =>
        {
            _log.LogInfo($"Online page: {label}");
            try
            {
                run();
            }
            catch (Exception e)
            {
                _log.LogError($"Online page: {e}");
            }
        }), InputTrigger.Pressed);

    // interop hands a struct with references over as a boxed object, a List<T> or T[] of it wants the bytes inside
    internal static unsafe void Append(Il2CppList.List<UIHintAction> hints, UIHintAction hint)
    {
        var add = IL2CPP.il2cpp_class_get_method_from_name(IL2CPP.il2cpp_object_get_class(hints.Pointer), "Add", 1);
        var arguments = stackalloc void*[1];
        arguments[0] = (void*)IL2CPP.il2cpp_object_unbox(hint.Pointer);
        var error = IntPtr.Zero;
        IL2CPP.il2cpp_runtime_invoke(add, hints.Pointer, arguments, ref error);
        if (error != IntPtr.Zero)
            _log.LogError("Online page: the hint list refused a hint");
    }

    internal static unsafe Il2CppReferenceArray<UIHintAction> Pack(params UIHintAction[] hints)
    {
        var type = Il2CppClassPointerStore<UIHintAction>.NativeClassPtr;
        uint align = 0;
        var size = IL2CPP.il2cpp_class_value_size(type, ref align);
        var array = IL2CPP.il2cpp_array_new(type, (ulong)hints.Length);
        var data = (byte*)array + 4 * IntPtr.Size;
        for (var i = 0; i < hints.Length; i++)
            Buffer.MemoryCopy((void*)IL2CPP.il2cpp_object_unbox(hints[i].Pointer), data + i * size, size, size);
        return new Il2CppReferenceArray<UIHintAction>(array);
    }

    private static void Note(string text)
    {
        _note = text;
        _shownRows = -1;
    }

    private static void JoinServer()
    {
        var rows = Hooks.Browser.Rows;
        if (_focus >= rows.Count || !NetBehaviour.CanJoin(rows[_focus].Server))
            return;
        var server = rows[_focus].Server;
        if (!server.Password && !rows[_focus].Unlisted)
        {
            Hooks.Join(server.Host, server.Port, "");
            return;
        }
        Ask(server.Password ? "Password" : "Password, empty if it has none", "", Protocol.MaxNameLength * 2, password => Hooks.Join(server.Host, server.Port, password), null, !server.Password);
    }

    private static void JoinRoom()
    {
        var rooms = Hooks.Rooms.Listed;
        if (_focus >= rooms.Count)
            return;
        // already in it: straight to who is there
        if (Hooks.Rooms.Room != null && rooms[_focus].Code == Hooks.Rooms.Room.Code)
            Switch(View.Players);
        else
            Hooks.Rooms.Join(rooms[_focus].Code);
    }

    private static void AskAddress() => Ask("Server address", "12.34.56.78:7777", MaxAddressLength, text =>
    {
        var port = Protocol.DefaultPort;
        var colon = text.LastIndexOf(':');
        if (colon >= 0 && (!int.TryParse(text.Substring(colon + 1), out port) || port is < 1 or > 65535))
            return;
        var host = colon >= 0 ? text.Substring(0, colon) : text;
        if (!System.Net.IPAddress.TryParse(host, out _))
            return;
        _focus = Hooks.Browser.Add(host, port);
        _shownRows = -1;
    });

    private static void AskCode() => Ask("Room code", "", Protocol.RoomCodeLength, code => Hooks.Rooms.Join(code));

    private static void AskCreate()
    {
        var options = new Il2CppList.List<string>();
        options.Add("Public");
        options.Add("Private");
        _access = new UIWarnChoice("Access", options.Cast<Il2CppList.IReadOnlyList<string>>(), 0);
        Ask("Room name", "", Protocol.MaxRoomNameLength, name => Hooks.Rooms.Create(name, _access != null && _access.Index == 1), _access);
    }

    private static void Ask(string label, string placeholder, int max, Action<string> done, UIWarnField second = null, bool allowEmpty = false)
    {
        CloseWarn();
        _log.LogInfo($"Online page: ask {label}");
        _field = new UIWarnText(label, "", placeholder, (Il2CppSystem.Func<string, string>)(Func<string, string>)(typed => typed.Length > max ? typed.Substring(0, max) : typed));
        var fields = new Il2CppList.List<UIWarnField>();
        fields.Add(_field);
        if (second != null)
            fields.Add(second);
        var actions = Pack(
            Hint("OK", InputActionId.NavConfirm, () =>
            {
                var text = _field?.Text?.Trim() ?? "";
                CloseWarn();
                if (text.Length > 0 || allowEmpty)
                    done(text);
            }),
            Hint("Cancel", InputActionId.NavCancel, CloseWarn));
        _warn = UIHints.OpenWarn(label, fields.Cast<Il2CppList.IReadOnlyList<UIWarnField>>(), false, actions);
        _log.LogInfo("Online page: asked");
    }

    private static void Say(string text)
    {
        if (!string.IsNullOrEmpty(text))
            _log.LogInfo($"Online page: {text}");
    }

    private static void CloseWarn()
    {
        _warn?.Dispose();
        _warn = null;
        _field = null;
        _access = null;
    }
}
#endif
