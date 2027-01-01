#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using HarmonyLib;
using LiteNetLib.Utils;
using NightRunnersMP.Shared;
using PlanetJem.Input;
using PlanetJem.Multiplayer;
using PlanetJem.Phone;
using PlanetJem.Races;
using PlanetJem.UI;
using PlanetJem.UI.Pause;
using UnityEngine;
using Il2CppList = Il2CppSystem.Collections.Generic;

namespace NightRunnersMP;

// my side of a crew battle: the offer on the phone, my own race starting by itself, watching the others and the card in between.
// the server runs the battle
internal sealed class CrewBattle
{
    public sealed class Host
    {
        public CrewState Crews;
        public Spectate Spectate;
        public Dictionary<byte, Remote> Remotes;
        public Func<byte> Me;
        public Func<RCC_CarControllerV3> Car;
        public Func<bool> Busy;
        public Func<NetRaces> Races;
        public Action<NetDataWriter> Send;
        public Action<string> Say;
        public Func<bool> Staging;
    }

    private const string TextKey = "nrmp-battle";
    // the finish stays on screen this long before the card covers it
    private const float FinishSeconds = 3f;
    private const float FadeSeconds = 0.6f;
    private const float SettleSeconds = 1.5f;
    private const float StuckSeconds = 45f;
    private const float InviteSeconds = 8f;
    private const float WatchSeconds = 2f;
    private const float ThereSeconds = 20f;
    private const float PhotoSeconds = 5f;
    private const float EndingSeconds = 8f;
    private const InputActionId LeaveKey = InputActionId.DriveInteract;

    private sealed class Seen
    {
        public BattleInfo Info;
        public float EndsAt;
        public float StageAt;
    }

    public static bool Enabled = true;
    private static CrewBattle _current;
    private static ManualLogSource _log;

    private readonly Host _host;
    private readonly NetDataWriter _writer = new();
    private bool _greeted;
    private readonly Dictionary<int, Seen> _seen = new();
    private Seen _mine;
    // another crews' battle, or my own crew's when i don't drive
    private int _follow;
    private float _nextCar;
    private int _sentCar;
    private byte _sentClass;
    private float _thereBy;
    private float _followAt;
    private float _nextInvite;
    private float _nextWatch;
    private float _ridingAt;
    private float _dark;
    private byte _riding = Protocol.NoSlot;
    private int _texted;
    private bool _wasIn;
    private bool _raced;
    private float _nextSkip;
    private static RaceHost _race;
    private static bool _ending;
    private static float _waitSince;
    private static float _waitAt;

    public BattleBoard Board { get; private set; }
    public BattleInfo Now => _mine?.Info;

    public CrewBattle(Host host)
    {
        _host = host;
        _current = this;
    }

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        var phone = typeof(PhoneController);
        harmony.Patch(AccessTools.Method(phone, "RouteText"), new HarmonyMethod(typeof(CrewBattle), nameof(RouteText)));
        harmony.Patch(AccessTools.Method(phone, "GetTextPrompts"), postfix: new HarmonyMethod(typeof(CrewBattle), nameof(Prompts)));
        harmony.Patch(AccessTools.Method(typeof(changeScene), "Update"), new HarmonyMethod(typeof(CrewBattle), nameof(Entrance)));
        harmony.Patch(AccessTools.Method(typeof(RaceHost.__c), "_PhotoFinishAsync_b__34_0"), postfix: new HarmonyMethod(typeof(CrewBattle), nameof(PhotoWait)));
        harmony.Patch(AccessTools.Method(typeof(RaceHost), "ConsumeCinematicSkipPress"), postfix: new HarmonyMethod(typeof(CrewBattle), nameof(EndingWait)));
#if RACE_TEST
        harmony.Patch(AccessTools.Method(typeof(PlanetJem.Races.RacePlayerCheckpoints), "PlayerCar"), new HarmonyMethod(typeof(RaceDriver), nameof(RaceDriver.PlayerCar)));
#endif
    }

    public bool On => Enabled && Board is { On: true };

    public int Left => LeftOf(_mine);

    private static int LeftOf(Seen battle) => battle == null ? 0 : Mathf.Max(0, Mathf.CeilToInt(battle.EndsAt - Time.unscaledTime));

    public IEnumerable<BattleInfo> Live => _seen.Values.Select(s => s.Info).Where(b => b.Stage is BattleStage.LineUp or BattleStage.Between or BattleStage.Racing);

    public int Following => _follow;

    public bool Active => Held || _follow != 0;

    // covered by the card, no getting out of the car behind it
    public bool Covered => _dark > 0f;

    private Seen Shown => !Held && _follow != 0 ? _seen[_follow] : _mine;

    public int Side => Now == null || _host.Crews.Mine == null ? -1 : Array.IndexOf(Now.Crews, _host.Crews.Mine.Name);

    // from the line-ups to the result, for everyone who drives
    public bool Held => Now is { Stage: BattleStage.Between or BattleStage.Racing } && Drives(Now, _host.Me());

    // from my side's line-up on, the garage waits
    private bool CarLocked => Side >= 0 && (Held || Now.Stage == BattleStage.LineUp && Now.Locked[Side] && Drives(Now, _host.Me()));

    private static bool Drives(BattleInfo battle, byte slot) => battle.Drivers.Any(side => side.Exists(d => d.Slot == slot));

    public static bool Racer(BattleInfo battle, byte slot) => battle.Race < battle.Size && battle.Drivers.Any(side => battle.Race < side.Count && side[battle.Race].Slot == slot);

    public string Banner
    {
        get
        {
            if (_dark > 0.5f)
                return null;
            if (Active && Shown.Info is { Stage: BattleStage.Racing or BattleStage.Between } on && NetSystem.CurrentPlayerRace == null)
                return $"{Crew(on, 0)}  {on.Score[0]} - {on.Score[1]}  {Crew(on, 1)}  ·  RACE {on.Race + 1} OF {on.Size}  ·  {Pair(on)}{(Held ? "" : LeaveHint)}";
            if (Now == null || Side < 0)
                return null;
            var rival = Now.Crews[1 - Side];
            return Now.Stage switch
            {
                BattleStage.Offered when Side == 1 => $"{rival} CHALLENGE YOUR CREW  ·  {Left}",
                BattleStage.LineUp => $"CREW BATTLE VS {rival}  ·  LINE-UPS CLOSE IN {Left}{(CarLocked ? "  ·  YOUR CAR IS LOCKED IN" : (Now.Class == BattleRules.Classless ? "" : $"  ·  CLASS {BattleRules.ClassName(Now.Class)}") + (OnRoad ? "" : "  ·  DRIVE OUT ONTO THE ROAD"))}",
                BattleStage.Between when !Held => $"CREW BATTLE VS {rival}  ·  RACE {Now.Race + 1} IN {Left}",
                _ => null,
            };
        }
    }

    private static string LeaveHint => $"  ·  {GameInput.GetBindingDisplayName(LeaveKey)} TO LEAVE";

    private static string Crew(BattleInfo battle, int side) => SafeText.Clean(battle.Crews[side], Protocol.MaxCrewLength);

    private static string Driver(BattleInfo battle, int side) => battle.Race < battle.Drivers[side].Count ? SafeText.Clean(battle.Drivers[side][battle.Race].Name, Protocol.MaxNameLength) : "";

    private static string Pair(BattleInfo battle) => $"{Driver(battle, 0)} VS {Driver(battle, 1)}";

    private static bool OnRoad => GodConstant.Instance?.scene_currentType == GodConstant.Scene_currentType.FREEROAM;

    public void Clear()
    {
        Board = null;
        _greeted = false;
        _sentCar = 0;
        _nextCar = 0;
        _sentClass = BattleRules.NoCar;
        _follow = 0;
        End();
        _seen.Clear();
        _mine = null;
    }

    public void Receive(MsgType type, NetDataReader reader)
    {
        if (type == MsgType.CrewRatings)
        {
            Board = BattleBoard.Read(reader);
            if (On && !_greeted)
            {
                _greeted = true;
                Send(BattleAction.Hello);
            }
            return;
        }
        var read = BattleInfo.Read(reader);
        if (!_seen.TryGetValue(read.Id, out var battle))
            _seen[read.Id] = battle = new Seen();
        var fresh = battle.Info == null || battle.Info.Stage != read.Stage || battle.Info.Race != read.Race;
        battle.Info = read;
        battle.EndsAt = Time.unscaledTime + read.Left;
        if (_host.Crews.Mine != null && Array.IndexOf(read.Crews, _host.Crews.Mine.Name) >= 0)
            _mine = battle;
        if (!fresh)
            return;
        battle.StageAt = Time.unscaledTime;
        if (battle == Shown)
        {
            _nextInvite = 0;
            _nextWatch = 0;
            _thereBy = 0;
        }
        _log.LogInfo($"Crew battle {read.Id}: {read.Crews[0]} vs {read.Crews[1]}, {read.Stage}, race {read.Race + 1} of {read.Size}, {read.Score[0]}-{read.Score[1]}, {(Drives(read, _host.Me()) ? "I drive" : "I don't drive")}");
        if (read.Stage != BattleStage.None)
            return;
        _seen.Remove(read.Id);
        if (_follow == read.Id)
            _follow = 0;
        if (_mine == battle)
            _mine = null;
    }

    public string Follow(int id)
    {
        if (!_seen.TryGetValue(id, out var battle))
            return "That battle is over";
        if (battle.Info.Stage is not (BattleStage.Between or BattleStage.Racing))
            return "They're still picking their drivers";
        if (_host.Spectate.Active || _host.Busy() || NetSystem.CurrentPlayerRace != null)
            return "Finish what you're doing first, then watch the battle";
        if (!OnRoad || _host.Car() == null)
            return "Drive out onto the road first, then watch the battle";
        _follow = id;
        _followAt = Time.unscaledTime;
        _nextWatch = 0;
        _thereBy = 0;
        _log.LogInfo($"Crew battle: watching {battle.Info.Crews[0]} vs {battle.Info.Crews[1]}");
        return null;
    }

    public void Tell(string text) => _host.Say(text);

    public void Leave()
    {
        if (_follow == 0)
            return;
        _log.LogInfo("Crew battle: stopped watching");
        _follow = 0;
    }

    public byte ClassOf(byte slot)
    {
        var god = GodConstant.Instance;
        if (god == null)
            return BattleRules.NoCar;
        if (slot == _host.Me())
            return OnRoad && _host.Car() != null ? (byte)NetSystem.LocalSpec() : BattleRules.NoCar;
        var car = GameHooks.Net?.CarOf(slot);
        return car != null && NetSystem.TrySpecOf(god, car, out var spec) ? (byte)spec : BattleRules.NoCar;
    }

    // the server holds my car against the class and the line-up, so it hears about every change
    private void TellCar()
    {
        if (!_greeted || Time.unscaledTime < _nextCar || NetSystem.CurrentPlayerRace != null || _host.Spectate.Active)
            return;
        _nextCar = Time.unscaledTime + 1f;
        var tier = ClassOf(_host.Me());
        var car = _host.Car();
        var data = tier != BattleRules.NoCar ? car.carData : null;
        if (data == null)
            tier = BattleRules.NoCar;
        var key = data == null ? 0 : GodConstant.Instance.player_currentDrivingCarSaveID << 16 | Mathf.Clamp(data.carHP, 0, ushort.MaxValue);
        if (tier == _sentClass && key == _sentCar)
            return;
        _sentClass = tier;
        _sentCar = key;
        _log.LogInfo($"Crew battle: my car is {(data == null ? "away" : $"class {BattleRules.ClassName(tier)}, {data.carHP} hp, save {key >> 16}")}");
        Send(BattleAction.Car, "", tier, key);
    }

    public void Send(BattleAction action, string crew = "", int route = 0, int bet = 0, params byte[] slots)
    {
        _writer.Reset();
        _writer.Put((byte)MsgType.Battle);
        _writer.Put((byte)action);
        _writer.Put(crew);
        _writer.Put(route);
        _writer.Put(bet);
        _writer.Put((byte)slots.Length);
        foreach (var slot in slots)
            _writer.Put(slot);
        _host.Send(_writer);
    }

    public void Tick()
    {
        Guarded(() =>
        {
            Text();
            TellCar();
#if RACE_TEST
            RaceDriver.Tick(_host.Car(), _log, Side);
#endif
            if (_follow != 0 && (Held || Time.unscaledTime - _followAt > 1f && !PauseController.IsOpen && !PhoneController.IsRaised && GameInput.Released(LeaveKey)))
                Leave();
            if (Active && Shown.Info.Stage is BattleStage.Between or BattleStage.Racing)
                Run(Shown.Info);
            // home behind the card, the last finish stays on screen till then
            else if (_wasIn && (_dark >= 1f || Shown is not { Info.Stage: BattleStage.Over } over || Time.unscaledTime - over.StageAt > FinishSeconds + FadeSeconds * 2))
                End();
            SkipResults();
            Fade();
        });
    }

    // the finish photo stays until they press next, and the result only goes out after the ending
    private static void PhotoWait(ref bool __result) => __result |= Waited(false, PhotoSeconds);

    private static void EndingWait(ref bool __result)
    {
        if (_race == null)
            _race = UnityEngine.Object.FindObjectOfType<RaceHost>();
        // the intro asks too
        if (_race is { Phase: RacePhase.Outro })
            __result |= Waited(true, EndingSeconds);
    }

    private static bool Waited(bool ending, float seconds)
    {
        if (_current?.Now is not { Stage: BattleStage.Between or BattleStage.Racing or BattleStage.Over } battle || !Drives(battle, _current._host.Me()))
            return false;
        var now = Time.unscaledTime;
        if (ending != _ending || now - _waitAt > 1f)
            _waitSince = now;
        (_ending, _waitAt) = (ending, now);
        if (now - _waitSince < seconds)
            return false;
        _waitAt = 0f;
        _log.LogInfo($"Crew battle: past the {(ending ? "ending" : "finish photo")}");
        return true;
    }

    // the game keeps a finished racer on its results page until they press next
    private void SkipResults()
    {
        if (_dark < 1f || Time.unscaledTime < _nextSkip)
            return;
        _nextSkip = Time.unscaledTime + 1f;
        var page = UnityEngine.Object.FindObjectOfType<CinematicScreen>();
        if (page == null || page.Mode == 0 || page.rewardsPending_ || page.closing_ || page.HoldContinue && page.ContinuePressed)
            return;
        if (page.HoldContinue)
            page.ContinuePressed = true;
        else
            page.CloseHeld();
        _log.LogInfo("Crew battle: past the results page");
    }

    private void Run(BattleInfo battle)
    {
        var spectate = _host.Spectate;
        var car = _host.Car();
        if (!_wasIn)
        {
            _wasIn = true;
            _raced = false;
            spectate.Held = true;
            if (PauseController.IsOpen)
                PauseController.Current.Close(true, true);
        }
        if (OnRoad && !spectate.Active)
            spectate.KeepHome(car);
        var racing = NetSystem.CurrentPlayerRace != null;
        var now = Time.unscaledTime;
        if (racing)
        {
            _raced = true;
            return;
        }
        if (battle.Stage != BattleStage.Racing)
            _raced = false;
        if (Racer(battle, _host.Me()))
        {
            if (battle.Stage == BattleStage.Racing && PauseController.IsOpen)
                PauseController.Current.Close(true, true);
            // back in my own car behind the card, the game takes it to the start
            if (spectate.Active)
            {
                if (_dark >= 1f)
                    spectate.Stop(null);
                return;
            }
            if (battle.Stage == BattleStage.Racing && !_raced && OnRoad && car != null && !_host.Busy())
                StartRace(now);
            return;
        }
        if (battle.Stage != BattleStage.Racing || ToWatch(battle) is not { } target)
            return;
        if (_thereBy == 0)
            _thereBy = now + ThereSeconds;
        if (spectate.Riding)
        {
            if (!Racer(battle, spectate.Target.Id))
                spectate.Retarget(target);
        }
        else if (!spectate.Active && now >= _nextWatch && OnRoad && !_host.Busy())
        {
            _nextWatch = now + WatchSeconds;
            spectate.Start(target, car);
        }
    }

    // my own crew's driver, once the server has the race going
    private Remote ToWatch(BattleInfo battle)
    {
        var side = battle == Now && Side == 1 ? 1 : 0;
        var own = battle.Drivers[side][battle.Race].Slot;
        var other = battle.Drivers[1 - side][battle.Race].Slot;
        return _host.Remotes.TryGetValue(own, out var remote) && _host.Spectate.InRace(remote) || _host.Remotes.TryGetValue(other, out remote) && _host.Spectate.InRace(remote) ? remote : null;
    }

    private void StartRace(float now)
    {
        if (_host.Races() is not { } races)
            return;
        var first = Now.Drivers[0][Now.Race];
        var second = Now.Drivers[1][Now.Race];
        if (second.Slot == _host.Me())
        {
            var asked = races.Incoming?.TryCast<Il2CppList.List<NetRaces.IncomingInvite>>();
            for (var i = 0; asked != null && i < asked.Count; i++)
            {
                if (asked[i].From.Value != first.Slot || now < _nextInvite)
                    continue;
                _nextInvite = now + 1f;
                _log.LogInfo($"Crew battle: taking {first.Name}'s race");
                NetSystem.AcceptRaceInvite(asked[i].Key);
                return;
            }
            return;
        }
        if (now < _nextInvite)
            return;
        _nextInvite = now + InviteSeconds;
        var sent = NetSystem.SendRaceInvite(new PlanetJem.Net.PlayerSlot(second.Slot), (RaceId)Now.Route, 1, Now.Bet, false, true);
        _log.LogInfo($"Crew battle: race {Now.Race + 1} against {second.Name}, {(sent ? "asked" : "not asked")}");
    }

    private void End()
    {
        if (!_wasIn)
            return;
        _wasIn = false;
        _host.Spectate.Held = false;
        _host.Spectate.Stop(null);
    }

    private void Fade()
    {
        var dark = Dark();
        _dark = Mathf.MoveTowards(_dark, dark ? 1f : 0f, Time.unscaledDeltaTime / FadeSeconds);
    }

    private bool Dark()
    {
        var now = Time.unscaledTime;
        var spectate = _host.Spectate;
        if (Shown is not { } shown || NetSystem.CurrentPlayerRace != null)
            return false;
        if (spectate.Riding && _host.Staging())
            return false;
        var battle = shown.Info;
        if (battle.Stage == BattleStage.Over)
            return (_follow != 0 || Drives(battle, _host.Me())) && now - shown.StageAt > FinishSeconds && (LeftOf(shown) > 4 || spectate.Active);
        if (!Active)
            return false;
        // the leader still gets to the menu for a substitute
        if (battle.Stage == BattleStage.Between)
            return !PauseController.IsOpen && now - shown.StageAt > (battle.Results.Count > 0 ? FinishSeconds : 0f);
        if (now - shown.StageAt > StuckSeconds && _thereBy == 0 || _thereBy != 0 && now > _thereBy && !spectate.Riding)
            return false;
        if (Racer(battle, _host.Me()))
            return true;
        // nobody sees the car get there
        var riding = spectate.Riding && Racer(battle, spectate.Target.Id) ? spectate.Target.Id : Protocol.NoSlot;
        if (riding == Protocol.NoSlot)
            _riding = riding;
        else if (_riding == Protocol.NoSlot)
        {
            _riding = riding;
            _ridingAt = now;
        }
        return _riding == Protocol.NoSlot || now - _ridingAt < SettleSeconds;
    }

    private GUIStyle _style;
    private Texture2D _black;
    // the card fades out after its battle is gone
    private Seen _drawn;

    public void Draw()
    {
        if (Shown is { } shown)
            _drawn = shown;
        if (_dark <= 0f || _drawn == null)
            return;
        var battle = _drawn.Info;
        if (_black == null)
        {
            _black = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            _black.SetPixel(0, 0, Color.black);
            _black.Apply();
        }
        if (_style == null || _style.font != Avatars.TagFont)
            _style = new GUIStyle(GUI.skin.label) { font = Avatars.TagFont, richText = false, wordWrap = false };
        var was = GUI.color;
        GUI.color = new Color(1f, 1f, 1f, _dark);
        Hud.Texture(new Rect(0, 0, Screen.width, Screen.height), _black);
        var unit = Screen.height / 1080f;
        var middle = Screen.width / 2f;
        var over = battle.Stage == BattleStage.Over;
        var top = Screen.height * 0.24f;
        void Line(string text, float x, float y, float width, int size, TextAnchor anchor, Color colour)
        {
            _style.fontSize = Mathf.Max(8, Mathf.RoundToInt(size * unit));
            _style.alignment = anchor;
            _style.normal.textColor = colour;
            GUI.Label(new Rect(middle + (x - (anchor == TextAnchor.MiddleRight ? width : anchor == TextAnchor.MiddleCenter ? width / 2 : 0)) * unit, top + y * unit, width * unit, size * 1.6f * unit), text, _style);
        }
        var grey = new Color(0.62f, 0.62f, 0.62f);
        var tints = battle.Crews.Select(c => _host.Crews.ColourOf(c) ?? Color.white).ToArray();
        Line(over ? "FINAL RESULT" : (battle.Rated ? "CREW BATTLE" : "FRIENDLY CREW BATTLE") + (battle.Class == BattleRules.Classless ? "" : $"  ·  CLASS {BattleRules.ClassName(battle.Class)}"), 0, 0, 900, 26, TextAnchor.MiddleCenter, grey);
        Line(SafeText.Clean(battle.Crews[0], Protocol.MaxCrewLength), -130, 60, 800, 60, TextAnchor.MiddleRight, tints[0]);
        Line($"{battle.Score[0]} - {battle.Score[1]}", 0, 60, 260, 60, TextAnchor.MiddleCenter, Color.white);
        Line(SafeText.Clean(battle.Crews[1], Protocol.MaxCrewLength), 130, 60, 800, 60, TextAnchor.MiddleLeft, tints[1]);
        if (battle.Rated)
            for (var side = 0; side < 2; side++)
                Line(over ? $"{battle.Ratings[side]}  ({Signed(battle.Changes[side])})" : battle.Ratings[side].ToString(), side == 0 ? -130 : 130, 150, 500, 24, side == 0 ? TextAnchor.MiddleRight : TextAnchor.MiddleLeft, grey);
        for (var race = 0; race < battle.Size; race++)
        {
            var y = 240 + race * 56;
            var done = race < battle.Results.Count;
            var next = !over && race == battle.Race;
            for (var side = 0; side < 2; side++)
            {
                var name = race < battle.Drivers[side].Count ? SafeText.Clean(battle.Drivers[side][race].Name, Protocol.MaxNameLength) : "";
                var colour = done ? battle.Results[race] == side ? tints[side] : grey : next ? Color.white : grey;
                Line(name, side == 0 ? -130 : 130, y, 600, 32, side == 0 ? TextAnchor.MiddleRight : TextAnchor.MiddleLeft, colour);
            }
            Line(done ? battle.Results[race] switch { 0 => "◄", 1 => "►", _ => "VOID" } : next ? "NEXT" : over ? "NOT RUN" : $"RACE {race + 1}", 0, y, 240, 24, TextAnchor.MiddleCenter, next ? Color.white : grey);
        }
        Line(Foot(_drawn), 0, 240 + battle.Size * 56 + 60, 1400, 30, TextAnchor.MiddleCenter, Color.white);
        GUI.color = was;
    }

    private string Foot(Seen shown)
    {
        var battle = shown.Info;
        var leave = _follow != 0 && !Held ? LeaveHint : "";
        if (battle.Stage == BattleStage.Over)
            return battle.Winner < 2 ? $"{Crew(battle, battle.Winner)} WIN THE BATTLE" : "THE BATTLE ENDS EVEN";
        var mine = Racer(battle, _host.Me());
        if (battle.Stage == BattleStage.Racing)
            return mine ? "GET READY, YOU'RE UP" : (_thereBy == 0 ? $"RACE {battle.Race + 1} IS ABOUT TO START" : "TAKING YOU TO THE RACE") + leave;
        return $"{(mine ? "YOU DRIVE NEXT" : $"NEXT UP: {Pair(battle)}")}  ·  {RouteName(battle.Route)}  ·  {LeftOf(shown)}{leave}";
    }

    public static string Signed(int value) => value > 0 ? $"+{value}" : value.ToString();

    public static string RouteName(int route) => BoardScreen.Words(((RaceId)route).ToString());

    // only the leader can answer, so only their phone rings
    private void Text()
    {
        var asked = Now is { Stage: BattleStage.Offered } && Side == 1 && _host.Crews.IsLeader ? Now.Id : 0;
        if (asked == _texted || PhoneController.Current == null)
            return;
        if (_texted != 0)
            PhoneController.RemoveImportantText(TextKey);
        _texted = asked;
        if (asked == 0)
            return;
        PhoneController.PostImportantText(TextKey, SafeText.Clean(Now.Crews[0], Protocol.MaxCrewLength),
            $"Crew battle, {Sides(Now.Size)}. {RouteName(Now.Route)}. {(Now.Class == BattleRules.Classless ? "Any class" : $"Class {BattleRules.ClassName(Now.Class)} cars")}. {(Now.Bet > 0 ? $"${Now.Bet:N0} a race" : "No bet")}. You in?", PhoneTextType.Generic);
    }

    public static string Races(int size) => size == 1 ? "1 race" : $"{size} races";

    public static string Sides(int size) => $"{size}v{size}";

    private static bool OfferShown(PhoneController phone)
    {
        var texts = phone.texts_;
        var at = phone.currentText_;
        return _current != null && _current._texted != 0 && texts != null && at >= 0 && at < texts.Count && texts[at].Key == TextKey;
    }

    // the road entrance of a garage, meetspot or gas station
    private static bool Entrance(changeScene __instance)
    {
        var shut = false;
        Guarded(() =>
        {
            shut = _current != null && (_current.CarLocked || _current.Active);
            if (shut)
                __instance.hints_?.Hide();
        });
        return !shut;
    }

    private static bool RouteText(PhoneController __instance, bool confirm, bool cancel)
    {
        if (!confirm && !cancel)
            return true;
        var mine = false;
        Guarded(() =>
        {
            mine = OfferShown(__instance);
            if (!mine)
                return;
            _log.LogInfo($"Crew battle: {(confirm ? "accepted" : "turned down")} on the phone");
            _current.Send(confirm ? BattleAction.Accept : BattleAction.Decline);
            PhoneController.RemoveImportantText(TextKey);
            PhoneController.Lower();
        });
        return !mine;
    }

    private static void Prompts(PhoneController __instance, ref string left, ref string right)
    {
        string no = null, yes = null;
        Guarded(() =>
        {
            if (!OfferShown(__instance))
                return;
            no = "Decline";
            yes = "Accept";
        });
        if (yes == null)
            return;
        left = no;
        right = yes;
    }

    public string PageTest(string what)
    {
        if (what == "phone")
        {
            var phone = PhoneController.Current;
            if (phone == null)
                return "no phone";
            phone.RaisePhone();
            return $"raised, {phone.texts_.Count} texts, mine {OfferShown(phone)}";
        }
#if RACE_TEST
        if (what == "drive")
        {
            RaceDriver.On = true;
            return RaceDriver.State;
        }
#endif
        if (what == "watch")
            return Follow(Live.Select(b => b.Id).FirstOrDefault()) ?? "watching";
        if (what == "leave")
        {
            Leave();
            return "left";
        }
        if (what is "accept" or "decline")
        {
            Send(what == "accept" ? BattleAction.Accept : BattleAction.Decline);
            return "sent";
        }
        return Now == null ? $"no battle, live {string.Join("; ", Live.Select(b => $"{b.Id} {b.Stage}"))} following {_follow} dark {_dark:F1} riding {_host.Spectate.Riding}, board {(Board == null ? "none" : $"on {Board.On} size {Board.Size}")}"
            : $"{Now.Stage} race {Now.Race + 1} {Now.Score[0]}-{Now.Score[1]} left {Left} side {Side} held {Held} locked {CarLocked} class {BattleRules.ClassName(Now.Class)} dark {_dark:F1} raced {_raced} riding {_host.Spectate.Riding} on {_host.Spectate.Target?.Id} race {NetSystem.CurrentPlayerRace != null}";
    }

    private static void Guarded(Action run)
    {
        try
        {
            run();
        }
        catch (Exception e)
        {
            _log.LogError($"Crew battle: {e}");
        }
    }
}
#endif
