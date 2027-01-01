using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using NightRunnersMP.Shared;
using PlanetJem.Input.Cursor;
using Rewired;
using UnityEngine;

namespace NightRunnersMP;

// F7, mouse driven. game keys and mouse off while open. have to ask the game's cursor system for a free cursor or it relocks every frame
internal sealed class MultiplayerMenu
{
    private enum Page { Home, Teleport, Crew, Players, Cars, Profile, Settings, Servers, Character, Rooms }

    private enum Tab { Places, Players, Maps }

    private const KeyCode ToggleKey = KeyCode.F7;
    private const int CursorPriority = 1000;
    private const float RowHeight = 52f;
    private const float RowGap = 4f;
    private const float ButtonWidth = 100f;
    private const float AvatarIndent = 58f;

    private static readonly Color ScreenDim = new(0f, 0f, 0f, 0.5f);
    private static readonly Page[] Plain = { Page.Teleport, Page.Cars, Page.Crew, Page.Players, Page.Character, Page.Profile, Page.Settings };
    private static readonly Page[] WithRooms = { Page.Rooms, Page.Teleport, Page.Cars, Page.Crew, Page.Players, Page.Character, Page.Profile, Page.Settings };
    private const int MaxCodeLength = Protocol.RoomCodeLength;
    private const int MaxPasswordLength = 64;
    private const int MaxAddressLength = 64;

    private readonly ManualLogSource _log;
    private readonly CarPicker _picker;
    private readonly CrewState _crews;
    private readonly PlayerRace _race;
    private readonly Teleports _teleports;
    private readonly Maps _maps;
    private readonly Teleports.Locate _locate;
    private readonly Action _applyCollisions;
    private readonly Traffic _traffic;
    private readonly NetStats _stats;
    private readonly Spectate _spectate;
    private readonly Func<bool> _canWatch;
    private readonly ServerBrowser _browser;
    private readonly Action<string, int, string> _join;
    private readonly Online _online;
    private Page[] Destinations => _online.Active ? WithRooms : Plain;
    private string _roomDraft = "";
    private bool _typingRoom;
    private bool _typingCode;
    private bool _privateRoom;
    private bool _connected;
    private string _password = "";
    private string _passwordFor = "";
    private string _address = "";
    private bool _typingAddress;
    private readonly Il2CppSystem.Object _cursorOwner = new();
    private MenuUi _ui;
    private Il2CppSystem.IDisposable _cursor;
    private bool _open;
    private Page _page;
    private Tab _tab;
    private bool _roaming;
    private int _selected;
    private int _listPage;
    private int _pageCount = 1;
    private string _primary;
    private Action _primaryAction;
    private RCC_CarControllerV3 _carShown;
    private string _carName = "ON FOOT";
    private string _carSpec = "";
    private List<Teleports.Place> _places = new();
    private bool _cursorWasVisible;
    private CursorLockMode _cursorWasLocked;
    private string _crewDraft = "";
    private bool _storage;
    private int _sure = -1;
    // OnGUI runs once per event, the lists only get built once a frame
    private int _builtFrame = -1;
    private bool _fresh;
    private readonly List<(string Title, string Subtitle, string Hash, CustomMap Map, int Count)> _rooms = new();
    private readonly List<Teleports.Place> _here = new();
    private readonly List<Teleports.Place> _teleportRows = new();
    private readonly List<CrewInfo> _others = new();
    private readonly List<Remote> _loose = new();
    private readonly List<(string Name, Texture2D Picture, bool Has, Remote Who)> _players = new();
    private static readonly int[] CrewColours = { 0xE53935, 0xFB8C00, 0xFDD835, 0x43A047, 0x00ACC1, 0x1E88E5, 0x8E24AA, 0xEC407A, 0xFFFFFF };
    private const float SwatchSide = 22f;
    private readonly HashSet<car_carOrigin.ModelType> _owned = new();
    private List<CarPicker.Stored> _stored = new();

    public bool IsOpen => _open;

    public int Ping { get; set; } = -1;

    public MultiplayerMenu(ManualLogSource log, CarPicker picker, CrewState crews, PlayerRace race, Teleports teleports, Maps maps, Teleports.Locate locate, Action applyCollisions, Traffic traffic,
        NetStats stats, Spectate spectate, Func<bool> canWatch, ServerBrowser browser, Action<string, int, string> join, Online online)
    {
        _online = online;
        _browser = browser;
        _join = join;
        _stats = stats;
        _spectate = spectate;
        _canWatch = canWatch;
        _log = log;
        _picker = picker;
        _crews = crews;
        _race = race;
        _teleports = teleports;
        _maps = maps;
        _locate = locate;
        _applyCollisions = applyCollisions;
        _traffic = traffic;
    }

    public void Draw(bool connected, bool blocked, string myName, Texture2D myPicture, bool hasPicture, ICollection<Remote> remotes, RCC_CarControllerV3 car)
    {
        _connected = connected;
        if (!connected && !(_open && _page == Page.Servers))
        {
            if (_open)
                SetOpen(false);
            return;
        }
        ReadCar(car);
        var e = Event.current;
#if GAME_ONLINE
        // the game's own ONLINE page is the menu here
        if (!_open)
            return;
#endif
        if (e.type == EventType.KeyDown && e.keyCode == ToggleKey && !blocked)
        {
            if (!_open)
                Open(_spectate.Active ? Page.Players : Page.Home);
            SetOpen(!_open);
            e.Use();
            return;
        }
        _ui ??= new MenuUi();
        _ui.Prepare();
        if (!_open)
        {
            return;
        }

        // in case the cursor system isn't up yet
        Cursor.visible = true;
        Cursor.lockState = CursorLockMode.None;
        _ui.Fill(new Rect(0, 0, Screen.width, Screen.height), ScreenDim);

        var scale = Mathf.Min(Screen.width / MenuUi.DesignWidth, Screen.height / MenuUi.DesignHeight);
        var matrix = GUI.matrix;
        GUI.matrix = Matrix4x4.TRS(
            new Vector3((Screen.width - MenuUi.DesignWidth * scale) / 2, (Screen.height - MenuUi.DesignHeight * scale) / 2, 0),
            Quaternion.identity, new Vector3(scale, scale, 1));
        _fresh = _builtFrame != Time.frameCount;
        _builtFrame = Time.frameCount;
        try
        {
            var players = remotes.Count + 1;
            _ui.DrawFrame(PageTitle, PageSection, PageHint, _listPage + 1, _pageCount);
            _ui.DrawStatus(players, Protocol.MaxPlayers, Ping, _carName, _carSpec);
            _primary = null;
            _primaryAction = null;
            _pageCount = 1;
            switch (_page)
            {
                case Page.Home:
                    DrawHome(myName, players);
                    break;
                case Page.Teleport:
                    DrawTeleport(remotes, car);
                    break;
                case Page.Crew:
                    DrawCrew(remotes);
                    break;
                case Page.Players:
                    DrawPlayers(myName, myPicture, hasPicture, remotes, car);
                    break;
                case Page.Cars:
                    DrawCars(car);
                    break;
                case Page.Profile:
                    DrawProfile(myName, myPicture, hasPicture);
                    break;
                case Page.Settings:
                    DrawSettings();
                    break;
                case Page.Servers:
                    DrawServers();
                    break;
                case Page.Character:
                    DrawCharacter();
                    break;
                case Page.Rooms:
                    DrawRooms();
                    break;
            }
            DrawSoftKeys();
        }
        finally
        {
            GUI.matrix = matrix;
        }

        if (e.type == EventType.KeyDown)
        {
            HandleKey(e);
            e.Use();
        }
    }

    private string PageTitle => _page switch
    {
        Page.Crew => _crews.Mine != null ? _crews.Mine.Name : "Start or join a crew",
        Page.Players => "Players on this server",
        Page.Cars => "Select a car",
        Page.Teleport => "",
        Page.Profile => "Your profile",
        Page.Settings => "Settings",
        Page.Character => "Pick your character",
        Page.Servers => "Pick a server",
        Page.Rooms => "Pick a room",
        _ => "Select a destination",
    };

    private string MapName => _maps.Current?.Name ?? "Ikaho";

    private string PageSection => _page == Page.Home ? "MAIN MENU" : _page == Page.Teleport ? $"TELEPORT  ·  {MapName.ToUpperInvariant()}" : _page.ToString().ToUpperInvariant();

    private string PageHint => _page switch
    {
        Page.Teleport when _race.Busy => "Finish your race first.",
        Page.Teleport when _maps.Status.Length > 0 => _maps.Status,
        Page.Teleport when _tab == Tab.Maps => "Maps go in the game's Maps folder. Everyone needs the same files to meet.",
        Page.Teleport when _tab == Tab.Players => $"Players on {MapName} only. You land behind their car.",
        Page.Teleport => $"Places on {MapName} only. Click a place, click again to go.",
        Page.Cars => "Click a car, then add it to your garage.",
        Page.Crew when _crews.Mine == null => "Type a name to start a crew.",
        Page.Settings => "Only changes your own game.",
        Page.Character when Characters.Rows.Count == 0 => "The list shows once you're out in the world.",
        Page.Character => "Who other players see when you're on foot. You can't see yourself.",
        Page.Servers when _typingAddress => "Type the server's address, like 12.34.56.78 or 12.34.56.78:7777, then press Enter.",
        Page.Servers => _browser.Status,
        Page.Rooms when _typingRoom => "Type a name for your room, then press Enter.",
        Page.Rooms when _typingCode => "Type the room's code, then press Enter.",
        Page.Rooms when _online.InOwnRoom => $"Your room's code is {_online.Room.Code}. Give it to whoever you want in.",
        Page.Rooms => "Everyone on a server starts in the HUB. A room is your own lobby on it.",
        Page.Players => "Race: walk up to a car at a PA, or flash your headlights twice behind one on the road.",
        Page.Profile => $"{ToggleKey} or Esc closes the menu.",
        _ => "Click a row twice, or select it and press the red key.",
    };

    private void ReadCar(RCC_CarControllerV3 car)
    {
        if (car == _carShown)
            return;
        _carShown = car;
        var origin = car != null && car.carLocal != null ? car.carLocal.carOrigin : null;
        _carName = origin != null ? PlanetJem.Localization.Locale.GetCarModelName(origin, false) : "ON FOOT";
        _carSpec = car != null ? $"{car._wheelTypeChoise}  ·  {car.totalGears}-SPEED" : "";
    }

    private void DrawSoftKeys()
    {
        var last = _page == Page.Home || !_connected;
        if (_ui.SoftKey(0, last ? "Close" : "Back", false, true))
        {
            if (last)
                SetOpen(false);
            else
                Open(Page.Home);
        }
        if (_ui.SoftKey(1, "Next page", false, _pageCount > 1))
            _listPage = (_listPage + 1) % _pageCount;
        if (_ui.SoftKey(2, _primary ?? "Enter", true, _primaryAction != null))
            _primaryAction();
    }

    // one page of rows, wheel pages. click selects, second click opens
    private void DrawList(Rect area, int count, Action<Rect, int> row, Action<int> open = null, bool canSelect = true)
    {
        var fit = Mathf.Max(1, Mathf.FloorToInt((area.height + RowGap) / (RowHeight + RowGap)));
        _pageCount = Math.Max(1, (count + fit - 1) / fit);
        var e = Event.current;
        if (e.type == EventType.ScrollWheel && area.Contains(e.mousePosition))
        {
            _listPage += Math.Sign(e.delta.y);
            e.Use();
        }
        _listPage = Mathf.Clamp(_listPage, 0, _pageCount - 1);
        for (var i = _listPage * fit; i < Math.Min(count, (_listPage + 1) * fit); i++)
        {
            var rect = new Rect(area.x, area.y + (i % fit) * (RowHeight + RowGap), area.width, RowHeight);
            _ui.Row(rect, canSelect && i == _selected);
            row(rect, i);
            _ui.EndRow();
            if (!canSelect || !MenuUi.Clicked(rect))
                continue;
            if (i == _selected)
                open?.Invoke(i);
            else
                _selected = i;
        }
    }

    private static Rect ButtonIn(Rect row, int fromRight) =>
        new(row.xMax - (fromRight + 1) * (ButtonWidth + 6), row.y + 8, ButtonWidth, row.height - 16);

    private void DrawHome(string myName, int players)
    {
        var page = Destinations[Mathf.Clamp(_selected, 0, Destinations.Length - 1)];
        _primary = "Open";
        _primaryAction = () => Open(page);
        DrawList(MenuUi.List, Destinations.Length, (rect, i) =>
        {
            _ui.RowNumber(rect, i + 1);
            var (title, subtitle, right) = Destinations[i] switch
            {
                Page.Rooms => ("ROOMS", _online.InOwnRoom ? _online.Room.Name : "HUB", _online.Room != null ? $"{_online.Room.Members.Count:00}/{_online.Room.Max}" : null),
                Page.Teleport => ("TELEPORT", _maps.Current?.Name ?? "Places, players and maps", null),
                Page.Crew => ("CREW", _crews.Mine?.Name ?? "No crew yet", null),
                Page.Players => ("PLAYERS", "Everyone on this server", $"{players:00}/{Protocol.MaxPlayers}"),
                Page.Settings => ("SETTINGS", "Your game", null),
                Page.Cars => ("CARS", "Spawn any car into your garage", null),
                Page.Character => ("CHARACTER", Characters.Worn, null),
                _ => ("PROFILE", myName, (string)null),
            };
            _ui.RowText(rect, title, subtitle, right);
        }, i => Open(Destinations[i]));
    }

    // haruna first, then my maps, then maps others are on that i can't join
    private void ListMaps(ICollection<Remote> remotes)
    {
        var here = _maps.Current?.Hash ?? "";
        var rooms = _rooms;
        rooms.Clear();
        rooms.Add(("Ikaho", "Mount Haruna  ·  Base game", "", null, 0));
        rooms.AddRange(_maps.Installed.Select(m => (m.Name, Credit(m), m.Hash, m, 0)));
        foreach (var group in remotes.Where(r => rooms.All(room => room.Hash != r.MapHash)).GroupBy(r => r.MapHash))
        {
            var first = group.First();
            var otherVersion = _maps.Installed.Any(m => m.Id == first.MapId);
            rooms.Add((first.MapName, otherVersion ? "OTHER VERSION, you need the same files" : "NOT INSTALLED", group.Key, null, 0));
        }
        for (var i = 0; i < rooms.Count; i++)
        {
            var room = rooms[i];
            room.Count = remotes.Count(r => r.MapHash == room.Hash) + (here == room.Hash ? 1 : 0);
            rooms[i] = room;
        }
    }

    private static string Credit(CustomMap map)
    {
        var credit = map.Author.Length > 0 ? $"Custom map by {map.Author}" : "Custom map";
        return map.Converter.Length > 0 ? $"{credit}  ·  Converted by {map.Converter}" : credit;
    }

    private void DrawMaps()
    {
        var here = _maps.Current?.Hash ?? "";
        var rooms = _rooms;
        void Pick(int i)
        {
            var room = rooms[i];
            if (_race.Busy || _maps.Busy || _teleports.Busy || room.Hash == here)
                return;
            if (room.Map != null && !_maps.OnPort)
                EnterMap(room.Map);
            else if (room.Hash.Length == 0)
                BackToHaruna();
        }
        if (_selected < rooms.Count && !_race.Busy && !_maps.Busy && !_teleports.Busy && rooms[_selected].Hash != here
            && (rooms[_selected].Hash.Length == 0 || rooms[_selected].Map != null && !_maps.OnPort))
        {
            var picked = _selected;
            (_primary, _primaryAction) = ("Travel", () => Pick(picked));
        }
        DrawList(MenuUi.List, rooms.Count, (rect, i) =>
        {
            var room = rooms[i];
            _ui.RowNumber(rect, i + 1);
            _ui.RowText(rect, room.Title, here == room.Hash ? $"{room.Subtitle}  ·  YOU ARE HERE" : room.Subtitle, $"{room.Count:00}/{Protocol.MaxPlayers}");
        }, Pick);
    }

    private void EnterMap(CustomMap map)
    {
        _maps.Enter(map);
        SetOpen(false);
    }

    private void BackToHaruna()
    {
        _maps.Leave();
        SetOpen(false);
    }

    private List<Teleports.Place> PlayersHere(ICollection<Remote> remotes)
    {
        if (!_fresh)
            return _here;
        var map = _maps.Current?.Hash ?? "";
        var road = SceneId.FromName(UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
        _here.Clear();
        foreach (var remote in remotes.Where(r => !r.IsBot && r.Interp.HasData && r.MapHash == map))
        {
            var atPa = map.Length == 0 && remote.Interp.Scene != road;
            var place = _teleports.ToPlayer(remote, _locate, atPa, map.Length > 0);
            place.Kind = remote.Racing ? "IN A RACE" : remote.Ride.Phase == RidePhase.Riding ? "RIDING ALONG" : remote.Spectating ? "WATCHING A RACE" : atPa ? "AT A PA" : "ON THE ROAD";
            _here.Add(place);
        }
        return _here;
    }

    private void DrawTeleport(ICollection<Remote> remotes, RCC_CarControllerV3 car)
    {
        var players = PlayersHere(remotes);
        var rows = _teleportRows;
        if (_fresh)
        {
            ListMaps(remotes);
            rows.Clear();
            var god = GodConstant.Instance;
            _roaming = god != null && god.scene_currentType == GodConstant.Scene_currentType.FREEROAM;
            // way out for when the game won't give you the get in prompt
            if (god != null && god.scene_currentType == GodConstant.Scene_currentType.MEETSPOT)
                rows.Add(new() { Name = "Leave PA", Kind = "EXIT", Run = () => _teleports.LeavePa() });
            rows.AddRange(_places);
        }
        DrawTab(Tab.Places, "PLACES", rows.Count);
        DrawTab(Tab.Players, "PLAYERS", players.Count);
        DrawTab(Tab.Maps, "MAPS", _rooms.Count);
        if (_tab == Tab.Maps)
            DrawMaps();
        else if (_tab == Tab.Players)
            DrawPlaces(players, car, $"Nobody else is on {MapName} right now.");
        else
            DrawPlaces(rows, car, "");
    }

    private void DrawTab(Tab tab, string label, int count)
    {
        if (!_ui.Tab((int)tab, label, $"{count:00}", _tab == tab))
            return;
        _tab = tab;
        _selected = 0;
        _listPage = 0;
    }

    private void DrawPlaces(List<Teleports.Place> rows, RCC_CarControllerV3 car, string empty)
    {
        var free = !_race.Busy && !_teleports.Busy && !_maps.Busy;
        void Pick(int i)
        {
            if (free)
                Travel(rows[i]);
        }
        if (_selected < rows.Count && free)
        {
            var picked = _selected;
            _primary = "Teleport";
            _primaryAction = () => Pick(picked);
        }
        if (rows.Count == 0)
            GUI.Label(new Rect(MenuUi.List.x + 14, MenuUi.List.y, MenuUi.List.width - 28, RowHeight), empty, _ui.Text);
        DrawList(MenuUi.List, rows.Count, (rect, i) =>
        {
            _ui.RowNumber(rect, i + 1);
            _ui.RowText(rect, rows[i].Name, rows[i].Kind, Far(rows[i], car));
        }, Pick);
    }

    // car sits in the PA's own scene while parked there, nothing to measure against
    private string Far(Teleports.Place place, RCC_CarControllerV3 car)
    {
        if (!_roaming || car == null || place.Pose == null || !place.Pose(out var position, out _))
            return "";
        var metres = Vector3.Distance(position, car.transform.position);
        return metres < 1000f ? $"{metres:0} m" : $"{metres / 1000f:0.0} km";
    }

    private void Travel(Teleports.Place place)
    {
        SetOpen(false);
        if (place.Run != null)
            place.Run();
        else
            _teleports.Go(place);
    }

    private void DrawSettings()
    {
        DrawList(MenuUi.List, 2, (rect, i) =>
        {
            if (i == 1)
            {
                _ui.RowText(rect, "TRAFFIC", "Turns traffic off on your screen only, everyone else keeps theirs", null, 14f);
                if (_ui.Button(ButtonIn(rect, 0), Traffic.Off.Value ? "OFF" : "ON"))
                    _traffic.Toggle();
                return;
            }
            var on = NetBehaviour.PlayerCollisions.Value;
            _ui.RowText(rect, "PLAYER COLLISIONS", "Other players' cars are solid on your screen", null, 14f);
            if (_ui.Button(ButtonIn(rect, 0), on ? "ON" : "OFF"))
            {
                NetBehaviour.PlayerCollisions.Value = !on;
                _applyCollisions();
            }
        }, canSelect: false);
    }

    // row 0 is random, the game's figures follow
    private void DrawCharacter()
    {
        if (_fresh)
            Characters.Scan(_log);
        var rows = Characters.Rows;
        _primary = "Wear";
        _primaryAction = () => WearCharacter(_selected);
        DrawList(MenuUi.List, rows.Count + 1, (rect, i) =>
        {
            _ui.RowNumber(rect, i + 1);
            if (i == 0)
                _ui.RowText(rect, "RANDOM", "Whoever is free", Characters.Picked ? null : "WORN");
            else
                _ui.RowText(rect, rows[i - 1].Name, rows[i - 1].CrewName, Characters.Wears(rows[i - 1]) ? "WORN" : null);
        }, WearCharacter);
    }

    private void WearCharacter(int row)
    {
        if (row <= 0 || row > Characters.Rows.Count)
            Characters.WearRandom();
        else
            Characters.Wear(Characters.Rows[row - 1]);
    }

    private void DrawServers()
    {
        if (_fresh)
            _browser.Tick();
        var rows = _browser.Rows;
        var area = MenuUi.List;
        var picked = _selected < rows.Count ? rows[_selected] : null;
        var key = picked != null ? $"{picked.Server.Host}:{picked.Server.Port}" : "";
        if (key != _passwordFor)
        {
            // the saved password only ever goes back to the server it was saved for
            _password = picked is { Saved: true } ? NetBehaviour.JoinKey ?? "" : "";
            _passwordFor = key;
        }
        var locked = picked != null && picked.Server.Password;
        var typed = locked || picked is { Unlisted: true };
        var field = new Rect(area.x + 120, area.y, area.width - 120 - (ButtonWidth + 12) * 2, 48);
        if (_typingAddress)
        {
            GUI.Label(new Rect(area.x, area.y, 120, 48), "ADDRESS", _ui.Small);
            _ui.Input(field, _address);
        }
        else if (typed)
        {
            GUI.Label(new Rect(area.x, area.y, 120, 48), "PASSWORD", _ui.Small);
            _ui.Input(field, new string('*', _password.Length));
        }
        else
        {
            GUI.Label(new Rect(area.x, area.y, field.xMax - area.x, 48), picked != null ? "NO PASSWORD ON THIS SERVER" : "", _ui.Small);
        }
        if (_ui.Button(new Rect(area.xMax - ButtonWidth * 2 - 12, area.y + 8, ButtonWidth, 32), _typingAddress ? "CANCEL" : "ADDRESS"))
        {
            _typingAddress = !_typingAddress;
            _address = "";
        }
        if (_ui.Button(new Rect(area.xMax - ButtonWidth, area.y + 8, ButtonWidth, 32), "REFRESH"))
            _browser.Refresh();

        _primary = _typingAddress ? "Add" : "Join";
        if (_typingAddress)
            _primaryAction = AddAddress;
        else if (picked != null && NetBehaviour.CanJoin(picked.Server) && (!locked || _password.Length > 0))
            _primaryAction = JoinPicked;
        DrawList(new Rect(area.x, area.y + 56, area.width, area.height - 56), rows.Count, (rect, i) =>
        {
            var row = rows[i];
            var server = row.Server;
            var state = !NetBehaviour.CanJoin(server) ? "OTHER NRMP VERSION" : row.Heard ? $"{row.Ping} ms" : "NO ANSWER YET";
            var title = server.Password ? $"{server.Name}  ·  LOCKED" : server.Name;
            _ui.RowText(rect, title, $"{server.Host}:{server.Port}  ·  {state}{(row.Saved ? "  ·  LAST JOINED" : "")}", $"{server.Players:00}/{server.Max}", 14f);
        }, i =>
        {
            if (_primaryAction != null && !_typingAddress)
                JoinPicked();
        });
    }

    private void DrawRooms()
    {
        if (_fresh)
            _online.RefreshList(Time.unscaledTime);
        var rows = _online.Listed;
        var area = MenuUi.List;
        var field = new Rect(area.x + 120, area.y, area.width - 120 - (ButtonWidth + 12) * 2, 48);
        if (_typingRoom || _typingCode)
        {
            GUI.Label(new Rect(area.x, area.y, 120, 48), _typingRoom ? "NAME" : "CODE", _ui.Small);
            _ui.Input(field, _roomDraft);
        }
        else
        {
            GUI.Label(new Rect(area.x, area.y, field.xMax - area.x, 48), _online.InOwnRoom ? $"IN {_online.Room.Name.ToUpperInvariant()}" : "IN THE HUB", _ui.Small);
        }
        if (_ui.Button(new Rect(area.xMax - ButtonWidth * 2 - 12, area.y + 8, ButtonWidth, 32), _typingRoom || _typingCode ? "CANCEL" : "NEW ROOM"))
        {
            _typingRoom = !_typingRoom && !_typingCode;
            _typingCode = false;
            _roomDraft = "";
        }
        if (_ui.Button(new Rect(area.xMax - ButtonWidth, area.y + 8, ButtonWidth, 32), _typingRoom ? (_privateRoom ? "PRIVATE" : "PUBLIC") : "CODE"))
        {
            if (_typingRoom)
            {
                _privateRoom = !_privateRoom;
            }
            else
            {
                _typingCode = !_typingCode;
                _roomDraft = "";
            }
        }

        var picked = _selected < rows.Count ? rows[_selected].Code : null;
        _primary = _typingRoom ? "Create" : "Join";
        if (_typingRoom && _roomDraft.Trim().Length > 0)
            _primaryAction = () =>
            {
                _online.Create(_roomDraft.Trim(), _privateRoom);
                SetOpen(false);
            };
        else if (_typingCode && _roomDraft.Trim().Length > 0)
            _primaryAction = () => JoinRoom(_roomDraft);
        else if (!_typingRoom && !_typingCode && picked != null && picked != (_online.Room?.Code ?? ""))
            _primaryAction = () => JoinRoom(picked);
        DrawList(new Rect(area.x, area.y + 56, area.width, area.height - 56), rows.Count, (rect, i) =>
        {
            var room = rows[i];
            var here = room.Code == (_online.Room?.Code ?? "");
            var friends = room.Friends > 0 ? $"  ·  {room.Friends} FRIEND{(room.Friends == 1 ? "" : "S")}" : "";
            _ui.RowText(rect, room.Name, $"{(room.Code.Length == 0 ? "Where everyone starts" : room.Code)}{(here ? "  ·  YOU'RE HERE" : "")}{friends}", $"{room.Players:00}/{room.Max}", 14f);
        }, i =>
        {
            if (_primaryAction != null && !_typingRoom && !_typingCode)
                _primaryAction();
        });
    }

    private void JoinRoom(string code)
    {
        _online.Join(code);
        _typingCode = false;
        _roomDraft = "";
        SetOpen(false);
    }

    private bool RoomKey(Event e)
    {
        if (_typingRoom)
            return Type(e, ref _roomDraft, Protocol.MaxRoomNameLength);
        if (_typingCode)
            return Type(e, ref _roomDraft, MaxCodeLength);
        return e.keyCode is KeyCode.Return or KeyCode.KeypadEnter;
    }

    private void AddAddress()
    {
        var text = _address.Trim();
        var port = Protocol.DefaultPort;
        var colon = text.LastIndexOf(':');
        if (colon >= 0 && (!int.TryParse(text.Substring(colon + 1), out port) || port is < 1 or > 65535))
            return;
        var host = colon >= 0 ? text.Substring(0, colon) : text;
        if (host.Split('.').Length != 4 || !System.Net.IPAddress.TryParse(host, out _))
            return;
        _selected = _browser.Add(host, port);
        _listPage = 0;
        _typingAddress = false;
        _address = "";
    }

    private void JoinPicked()
    {
        var rows = _browser.Rows;
        if (_selected >= rows.Count)
            return;
        var server = rows[_selected].Server;
        _log.LogInfo($"Joining {server.Name} at {server.Host}:{server.Port}");
        _join(server.Host, server.Port, server.Password || rows[_selected].Unlisted ? _password : "");
        SetOpen(false);
    }

    private void DrawProfile(string myName, Texture2D picture, bool hasPicture)
    {
        var area = MenuUi.List;
        Avatars.Draw(new Rect(area.x, area.y, 128, 128), picture, hasPicture, myName);
        GUI.Label(new Rect(area.x + 148, area.y + 26, area.width - 148, 40), PlayerStats.OwnTag(myName), _ui.Heading);
        var crew = PlayerStats.OwnCrew.Length > 0 ? PlayerStats.OwnCrew : "NO CREW";
        GUI.Label(new Rect(area.x + 148, area.y + 68, area.width - 148, 30), crew, _ui.Text);
        var god = GodConstant.Instance;
        if (god == null)
            return;
        Stat(0, "MONEY", $"${god.player_Money:N0}");
        Stat(1, "REP", god.player_gameRep.ToString("N0"));
        Stat(2, "CREW REP", god.player_RepCrew.ToString("N0"));
        Stat(3, "RECORD", $"{god.player_raceRecordWins} W / {god.player_raceRecordLoses} L");
    }

    private void Stat(int line, string label, string value)
    {
        var width = (MenuUi.List.width - RowGap) / 2;
        var rect = new Rect(MenuUi.List.x + line % 2 * (width + RowGap), MenuUi.List.y + 144 + line / 2 * (RowHeight + RowGap), width, RowHeight);
        _ui.Row(rect, false);
        GUI.Label(new Rect(rect.x + 14, rect.y, 180, rect.height), label, _ui.Small);
        GUI.Label(new Rect(rect.x + 194, rect.y, rect.width - 208, rect.height), value, _ui.Text);
        _ui.EndRow();
    }

    private void DrawCrew(ICollection<Remote> remotes)
    {
        if (_crews.Mine != null)
            DrawMyCrew(remotes);
        else
            DrawNoCrew();
    }

    private void DrawNoCrew()
    {
        var area = MenuUi.List;
        _ui.Input(new Rect(area.x, area.y, area.width, 48), _crewDraft);
        _primary = "Create crew";
        if (_crewDraft.Trim().Length > 0)
            _primaryAction = CreateCrew;

        var invites = _crews.Invites;
        var others = _others;
        if (_fresh)
        {
            others.Clear();
            others.AddRange(_crews.All.Where(c => !invites.Contains(c)));
        }
        GUI.Label(new Rect(area.x, area.y + 52, area.width, 26), invites.Count > 0 ? "INVITES AND CREWS" : "CREWS", _ui.Small);
        DrawList(new Rect(area.x, area.y + 80, area.width, area.height - 80), invites.Count + others.Count, (rect, i) =>
        {
            var crew = i < invites.Count ? invites[i] : others[i - invites.Count];
            _ui.RowText(rect, crew.Name, $"{crew.Members.Count} members", null, 14f);
            if (i >= invites.Count)
                return;
            if (_ui.Button(ButtonIn(rect, 0), "DECLINE"))
                _crews.Decline(crew.Name);
            if (_ui.Button(ButtonIn(rect, 1), "ACCEPT"))
                _crews.Accept(crew.Name);
        }, canSelect: false);
    }

    private void DrawMyCrew(ICollection<Remote> remotes)
    {
        var area = MenuUi.List;
        var crew = _crews.Mine;
        _primary = "Leave crew";
        _primaryAction = _crews.Leave;
        GUI.Label(new Rect(area.x, area.y, area.width, 26), $"LED BY {crew.Members[0].Name}", _ui.Small);
        if (_crews.IsLeader && _crews.CanColour)
            DrawCrewColours(area);

        // leader sees who to invite after the members
        var loose = _loose;
        if (_fresh)
        {
            loose.Clear();
            if (_crews.IsLeader)
                loose.AddRange(remotes.Where(r => !r.IsBot && r.Crew.Length == 0));
        }
        DrawList(new Rect(area.x, area.y + 30, area.width, area.height - 30), crew.Members.Count + loose.Count, (rect, i) =>
        {
            if (i >= crew.Members.Count)
            {
                var player = loose[i - crew.Members.Count];
                _ui.RowText(rect, player.Name, "Not in a crew", null, 14f);
                if (_ui.Button(ButtonIn(rect, 0), "INVITE"))
                    _crews.Invite(player.Id);
                return;
            }
            var member = crew.Members[i];
            _ui.RowText(rect, member.Name, member.Slot >= 0 ? "ONLINE" : "OFFLINE", null, 14f);
            if (_crews.IsLeader && member.SteamId != _crews.Id && _ui.Button(ButtonIn(rect, 0), "KICK"))
                _crews.Kick(member.SteamId);
        }, canSelect: false);
    }

    // the leader's pick shows on every member's name tag
    private void DrawCrewColours(Rect area)
    {
        var mine = _crews.MyColour;
        for (var i = 0; i < CrewColours.Length; i++)
        {
            var swatch = new Rect(area.xMax - (CrewColours.Length - i) * (SwatchSide + 4), area.y, SwatchSide, SwatchSide);
            if (CrewColours[i] == mine)
                _ui.Fill(new Rect(swatch.x - 2, swatch.y - 2, swatch.width + 4, swatch.height + 4), Color.white);
            _ui.Fill(swatch, CrewState.ToColor(CrewColours[i]));
            if (MenuUi.Clicked(swatch))
                _crews.SetColour(CrewColours[i]);
        }
        GUI.Label(new Rect(area.xMax - CrewColours.Length * (SwatchSide + 4) - 130, area.y, 120, 26), "TAG COLOUR", _ui.Small);
    }

    private void CreateCrew()
    {
        if (_crewDraft.Trim().Length == 0)
            return;
        _crews.Create(_crewDraft);
        _crewDraft = "";
    }

    private void DrawPlayers(string myName, Texture2D picture, bool hasPicture, ICollection<Remote> remotes, RCC_CarControllerV3 car)
    {
        var rows = _players;
        if (_fresh)
        {
            rows.Clear();
            rows.Add(($"{PlayerStats.OwnTag(myName)} (YOU)", picture, hasPicture, null));
            rows.AddRange(remotes.OrderBy(r => r.Id).Select(r => (r.Tag, r.Avatar, r.HasPicture, r)));
        }
        if (_spectate.Active)
            (_primary, _primaryAction) = ("Stop watching", () =>
            {
                SetOpen(false);
                _spectate.Stop("Stopped watching");
            });
        DrawList(MenuUi.List, rows.Count, (rect, i) =>
        {
            var (name, rowPicture, has, who) = rows[i];
            Avatars.Draw(new Rect(rect.x + 8, rect.y + 6, 40, 40), rowPicture, has, name);
            _ui.RowText(rect, name, who == null ? MyNetwork() : Network(who, remotes, car), null, AvatarIndent);
            if (who == null || who.IsBot)
                return;
            if (who.Racing && !_spectate.Active && _canWatch() && _ui.Button(ButtonIn(rect, 0), "WATCH") && _spectate.Start(who, car))
                SetOpen(false);
        }, canSelect: false);
    }

    private string MyNetwork() => _stats.Ping < 0 ? "" :
        $"Ping {_stats.Ping} ms  ·  loss {_stats.LossPercent:0.#}%  ·  down {_stats.DownKb:0.0} KB/s  ·  up {_stats.UpKb:0.0} KB/s";

    private string Network(Remote remote, ICollection<Remote> remotes, RCC_CarControllerV3 car)
    {
        var line = remote.Ping >= 0 ? $"Ping {remote.Ping} ms  ·  " : "";
        line += remote.MapHash.Length > 0 ? remote.MapName : "Mount Haruna";
        if (remote.Racing)
        {
            var rival = remotes.FirstOrDefault(r => r.Id == remote.RaceRival);
            line += rival != null ? $"  ·  racing {rival.Name}" : "  ·  racing";
        }
        else if (remote.Spectating)
            line += remote.Ride.Phase == RidePhase.Riding ? "  ·  riding along" : "  ·  watching a race";
        else if (car != null && remote.Shown && remote.LocalPosition is Vector3 position)
            line += $"  ·  {Vector3.Distance(position, car.transform.position):0} m away";
        return line;
    }

    private void DrawCars(RCC_CarControllerV3 car)
    {
        var area = MenuUi.List;
        var rows = _picker.Rows;
        GUI.Label(new Rect(area.x, area.y, area.width - 2 * ButtonWidth - 18, 26), _picker.Status, _ui.Small);
        if (_ui.Button(new Rect(area.xMax - 2 * ButtonWidth - 6, area.y - 2, ButtonWidth, 28), _storage ? "ADD CARS" : "STORAGE"))
        {
            _storage = !_storage;
            _sure = -1;
            _selected = 0;
            _listPage = 0;
            _fresh = true;
        }
        if (_storage)
        {
            DrawStorage(area);
            return;
        }
        if (_ui.Button(new Rect(area.xMax - ButtonWidth, area.y - 2, ButtonWidth, 28), _picker.Auto ? "AUTO" : "MANUAL"))
            _picker.Auto = !_picker.Auto;
        if (_fresh)
            _picker.Owned(_owned);
        if (_selected < rows.Count)
        {
            var row = rows[_selected];
            var auto = row.HasAuto && (_picker.Auto || !row.HasManual);
            _primary = $"Add {(auto ? "auto" : "manual")}";
            _primaryAction = () => _picker.Pick(rows[_selected], car);
        }
        DrawList(new Rect(area.x, area.y + 30, area.width, area.height - 30), rows.Count, (rect, i) =>
        {
            _ui.RowNumber(rect, i + 1);
            _ui.RowText(rect, rows[i].Name, rows[i].Details, _owned.Contains(CarKey.Model(rows[i].Model)) ? "OWNED" : null);
        }, i => _picker.Pick(rows[i], car));
    }

    // cars in the storage lot, DELETE then SURE? so one click can't lose a car
    private void DrawStorage(Rect area)
    {
        if (_fresh)
            _stored = _picker.InStorage();
        var stored = _stored;
        DrawList(new Rect(area.x, area.y + 30, area.width, area.height - 30), stored.Count, (rect, i) =>
        {
            _ui.RowNumber(rect, i + 1);
            _ui.RowText(rect, stored[i].Name, "In car storage");
            if (!_ui.Button(ButtonIn(rect, 0), _sure == stored[i].SaveId ? "SURE?" : "DELETE"))
                return;
            if (_sure == stored[i].SaveId)
            {
                _picker.Delete(stored[i]);
                _sure = -1;
            }
            else
            {
                _sure = stored[i].SaveId;
            }
        }, canSelect: false);
    }

    public void OpenCars()
    {
        Open(Page.Cars);
        if (!_open)
            SetOpen(true);
    }

    public void OpenServers()
    {
        Open(Page.Servers);
        if (!_open)
            SetOpen(true);
    }

    private void Open(Page page)
    {
        _page = page;
        if (page == Page.Teleport)
        {
            _tab = Tab.Places;
            _maps.Scan();
            _places = _maps.Current != null ? _maps.Places() : NearestFirst(_teleports.Places());
        }
        if (page == Page.Rooms)
        {
            _typingRoom = false;
            _typingCode = false;
            _roomDraft = "";
            _online.RefreshList(Time.unscaledTime, true);
        }
        if (page == Page.Servers)
        {
            _passwordFor = "";
            _typingAddress = false;
            _browser.Refresh();
        }
        _selected = 0;
        _listPage = 0;
        _pageCount = 1;
        _builtFrame = -1;
    }

    // PAs on top, each kind closest first
    private List<Teleports.Place> NearestFirst(List<Teleports.Place> places)
    {
        var car = _carShown;
        if (car == null || GodConstant.Instance?.scene_currentType != GodConstant.Scene_currentType.FREEROAM)
            return places;
        var from = car.transform.position;
        var far = new Dictionary<Teleports.Place, float>();
        foreach (var p in places)
            far[p] = p.Pose(out var at, out _) ? (at - from).sqrMagnitude : float.MaxValue;
        return places.OrderBy(p => p.Kind == "PA" ? "" : p.Kind, StringComparer.Ordinal).ThenBy(p => far[p]).ToList();
    }

    private void HandleKey(Event e)
    {
        if (e.keyCode == KeyCode.Escape)
        {
            EscGuard.Hold();
            SetOpen(false);
        }
        else if (_page == Page.Crew && _crews.Mine == null && Type(e, ref _crewDraft, Protocol.MaxCrewLength))
            CreateCrew();
        else if (_page == Page.Servers && ServerKey(e))
            _primaryAction?.Invoke();
        else if (_page == Page.Rooms && RoomKey(e))
            _primaryAction?.Invoke();
    }

    private bool ServerKey(Event e)
    {
        if (_typingAddress)
            return Type(e, ref _address, MaxAddressLength);
        var rows = _browser.Rows;
        if (_selected < rows.Count && (rows[_selected].Server.Password || rows[_selected].Unlisted))
            return Type(e, ref _password, MaxPasswordLength);
        return e.keyCode is KeyCode.Return or KeyCode.KeypadEnter;
    }

    // true on Enter
    private static bool Type(Event e, ref string text, int maxLength)
    {
        switch (e.keyCode)
        {
            case KeyCode.Return:
            case KeyCode.KeypadEnter:
                return true;
            case KeyCode.Backspace:
                if (text.Length > 0)
                    text = text.Substring(0, text.Length - 1);
                break;
            default:
                if (!char.IsControl(e.character) && text.Length < maxLength)
                    text += e.character;
                break;
        }
        return false;
    }

    private void SetOpen(bool open)
    {
        _open = open;
        if (open)
        {
            Avatars.FindFont();
            _cursorWasVisible = Cursor.visible;
            _cursorWasLocked = Cursor.lockState;
            if (GameCursor.IsReady)
                _cursor = GameCursor.Acquire(InputCursorMode.Unlocked, _cursorOwner, CursorPriority);
        }
        else
        {
            _cursor?.Dispose();
            _cursor = null;
            Cursor.visible = _cursorWasVisible;
            Cursor.lockState = _cursorWasLocked;
        }
        if (!ReInput.isReady)
            return;
        if (open || !EscGuard.Holding)
            ReInput.controllers.Keyboard.enabled = !open;
        ReInput.controllers.Mouse.enabled = !open;
    }
}
