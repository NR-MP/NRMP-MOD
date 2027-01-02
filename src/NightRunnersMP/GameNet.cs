#if GAME_ONLINE
using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using NightRunnersMP.Shared;
using PlanetJem.Multiplayer;
using PlanetJem.Net;
using UnityEngine;

namespace NightRunnersMP;

// runs the game's own car netcode in a room. the relay stands where the game's mesh would, the players that also run it are the session
internal sealed class GameNet
{
    private const int SendBuffer = Protocol.MaxGamePacketBytes;

    private readonly ManualLogSource _log;
    private readonly Action<byte, byte, byte[], int> _send;
    private readonly byte[] _out = new byte[SendBuffer];
    private readonly List<byte> _gone = new();
    private ModSession _session;
    private ISession _seen;
    private NetCars _cars;
    private BayClear _bays;
    private readonly CarJumps _jumps = new();
    private bool _jumpsFailed;
    private TrafficStands _stands;
    private bool _standsFailed;
    public readonly RaceView View;
    public readonly EndingCar Beside;
    private LampLog _lamps;
    private bool _lampsFailed;

    // own car and the cars of players on an older game, which the game's own netcode knows nothing of
    public Action<List<(byte Id, RCC_CarControllerV3 Car, string Name)>> OtherCars;
    private bool _baysFailed;
    private NetWorld _world;
    private NetProps _props;
    private NetTraffic _traffic;
    private NetMeetspotRooms _rooms;
    private NetAvatars _avatars;
    public NetAvatars Avatars => _avatars;
    public FreeWalk Walk;
    private NetPlaces _places;
    private NetRaces _races;
    private SessionClock _clock;
    private NetWriter _writer;
    private string _room;
    private byte _owner = Protocol.NoSlot;
    private byte _me = Protocol.NoSlot;
    private bool _broken;
    private int _in;
    private int _sent;
    private readonly int[] _inByType = new int[256];
    private readonly int[] _outByType = new int[256];
    private readonly bool[] _carSeen = new bool[Protocol.MaxRoomPlayers];
    private readonly bool[] _walkerSeen = new bool[Protocol.MaxRoomPlayers];
    private readonly HashSet<int> _firsts = new();
    private string _hits = "";
    private string _collisions = "";
    private string _worldLine = "";
    private double _nextWatch;
    private readonly string[] _phase = new string[Protocol.MaxRoomPlayers];
    private readonly double[] _phaseAt = new double[Protocol.MaxRoomPlayers];
    private double _nextPhase;
    private int _ignored;
    // 3.4.7 added this message and a link from the PA code to the props, 3.4.6 has neither
    private const NetMessageType PropGone = (NetMessageType)40;
    private static readonly bool PropGoneKnown = Enum.GetName(typeof(NetMessageType), PropGone) != null;
    private static readonly System.Reflection.PropertyInfo SpotProps = typeof(NetMeetspots).GetProperty("Props");

    private void WireProps()
    {
        var spots = _cars?.meetspots_;
        if (SpotProps == null || spots == null || SpotProps.GetValue(spots) != null)
            return;
        SpotProps.SetValue(spots, _props);
        _log.LogInfo("Game netcode: PA bays now clear their props through the game");
    }

    public GameNet(ManualLogSource log, Action<byte, byte, byte[], int> send)
    {
        _log = log;
        _send = send;
        View = new RaceView(log);
        Beside = new EndingCar(log);
        View.Held = () => Beside.Slot;
    }

    public bool Running => _session != null && !_broken;

    // the game draws this player's car, the mod's own copy stays away
    public bool Covers(byte slot) => Running && _session.Has(slot);

    public RCC_CarControllerV3 CarOf(byte slot)
    {
        if (slot == _me || !Covers(slot))
            return null;
        try
        {
            // ShownCarOf is empty while the car is out of view
            return slot < _cars.netCars_.Length ? _cars.netCars_[slot]?.Car : null;
        }
        catch (Exception e)
        {
            Break(e);
            return null;
        }
    }

    // the scene the last state of this player's car came from
    public byte SceneOf(byte slot)
    {
        try
        {
            return slot != _me && Covers(slot) && slot < _cars.netCars_.Length && _cars.netCars_[slot] is { HasState: true } ? View.RealScene(slot) : (byte)0;
        }
        catch (Exception e)
        {
            Break(e);
            return 0;
        }
    }

    public string Debug()
    {
        if (!Running)
            return "off";
        var body = PlanetJem.Walk.WalkBody.Current;
        var text = $"owner {_owner}, me {_me}, on foot as {(body != null && body.HasBody ? Model(body.ModelId) : "nobody")}, synced {_clock.IsSynced}, slots {_cars.SlotCount}, hits: {_cars.HitStatus}, collisions: {_cars.CollisionStatus}, world: {_world.Status}, radio: {PlanetJem.Core.GameMaster.Net?.RadioStatus ?? "none"}, props: {_props.Status}, traffic: {_traffic.Status}, meetspots: {_rooms?.Status}, bays: {_bays?.Props ?? 0} props and {_bays?.Racers ?? 0} racers cleared from under player cars";
        var own = GodConstant.Instance?.playerCar?.carLocal;
        if (own != null && own.garageExit)
            text += " | own car not driven off the garage exit yet, the game hides it from everyone else";
        foreach (var slot in _session.Slots)
        {
            var car = _cars.ShownCarOf(Slot(slot));
            text += $" | {slot}: {(car == null ? "no car" : $"{car.name} at {car.transform.position}")}";
            var held = slot < _cars.netCars_.Length ? _cars.netCars_[slot] : null;
            if (held != null && slot != _me)
                text += $" [{held.Model}, scene {held.Scene}{(View.Across(slot) ? $" (really {View.RealScene(slot)})" : "")}, {(held.Car != null ? "has car" : "no car object")}{(held.Spawning ? ", spawning" : "")}{(held.SpawnFailed ? ", spawn failed" : "")}{(held.StockStandIn ? ", stock stand-in" : "")}{(held.HasState ? "" : ", no state yet")}{(held.Ghosted ? ", ghosted" : "")}{(held.RaceHidden ? ", hidden by a race" : "")}{(held.MeetspotCensored ? ", hidden by a meetspot" : "")}{(held.IsParked ? $", parked {(held.parkedVisible_ ? "in view" : "out of view")}" : "")}{(car == null && held.Car != null ? $", not shown: tier {held.Tier}, visible {held.visible_}, placed {held.placed_}, object {(held.Car.gameObject.activeSelf ? "on" : "off")} at {held.Car.transform.position}, last state at {held.LastPosition.X:0},{held.LastPosition.Y:0},{held.LastPosition.Z:0}, newest state {_clock.SessionTime(UnityEngine.Time.realtimeSinceStartupAsDouble) - held.Interpolator.NewestTime:0.00}s old of {held.Interpolator.Count}{(held.Interpolator.IsStale ? ", stale" : "")}, flags {held.shown_.Flags}, out of range for {(held.OutOfRangeSince > 0 ? $"{UnityEngine.Time.realtimeSinceStartupAsDouble - held.OutOfRangeSince:0}s" : "0s")}" : "")}, shown {held.ShownCount} times]";
            var walker = _avatars.remotes_[slot]?.Avatar;
            if (walker != null)
                text += $", on foot {(walker.gameObject.activeInHierarchy ? "shown" : "hidden")} as {Model(walker.ModelId)} at {walker.transform.position}";
        }
        return text;
    }

    private static string Model(PlanetJem.Walk.AvatarModelId id) => $"crew {id.Crew} model {id.Index}";

    public ISession Session => _seen;
    public byte Me => _me;
    public RoomInfo Room { get; private set; }
    public RoomMember? MemberOf(byte slot) => Running ? Room?.Member(slot) : null;
    public NetMeetspotRooms Rooms => _rooms;
    public NetPlaces Places => _places;
    public bool Indoors(byte slot) => Running && _places.Get(_seen, Slot(slot)).Place is PlayerPlace.Garage or PlayerPlace.Storage or PlayerPlace.Meetspot;
    public NetRaces Races => _races;
    public IEnumerable<byte> Slots => _session.Slots;
    public string NameOf(byte slot) => _session.NameOf(slot);

    private readonly string[] _flagCodes = new string[Protocol.MaxRoomPlayers];
    private readonly Sprite[] _flags = new Sprite[Protocol.MaxRoomPlayers];

    private readonly byte[] _staff = new byte[Protocol.MaxRoomPlayers];
    private readonly Dictionary<byte, string> _here = new();

    // join and leave lines come from the game's own room feed, in the game's wording
    private void Announce(RoomInfo room, byte me, bool late)
    {
        var feed = PlanetJem.Core.GameMaster.Net?.feed_;
        var title = room.Name.Length > 0 ? room.Name : "NRMP";
        _gone.Clear();
        foreach (var slot in _here.Keys)
        {
            if (room.Member(slot) == null)
                _gone.Add(slot);
        }
        foreach (var slot in _gone)
        {
            var name = _here[slot];
            _here.Remove(slot);
            _log.LogInfo($"Room: {name} (slot {slot}) left");
            feed?.OnMemberLeft(_seen, new SessionMember(new PlayerSlot(slot), "", name), title, name, false);
        }
        foreach (var member in room.Members)
        {
            if (_here.ContainsKey(member.Slot))
                continue;
            _here[member.Slot] = member.Name;
            if (!late || member.Slot == me)
                continue;
            _log.LogInfo($"Room: {member.Name} (slot {member.Slot}) joined{(member.Native ? "" : ", on an older game version or a bot")}");
            feed?.OnMemberJoined(_seen, new SessionMember(new PlayerSlot(member.Slot), "", member.Name) { IsNewcomer = true }, title, member.Name);
        }
    }

    public Sprite FlagOf(byte slot) => slot < _flags.Length ? _flags[slot] : null;
    public byte StaffOf(byte slot) => slot < _staff.Length ? _staff[slot] : (byte)0;

    private void ReadFlags(RoomInfo room)
    {
        var flags = PlanetJem.Core.GameMaster.Net?.Flags;
        foreach (var member in room.Members)
        {
            if (member.Slot >= _flags.Length)
                continue;
            // same numbers as the game's NetStaff
            _staff[member.Slot] = (byte)member.Staff;
            if (member.Flag == _flagCodes[member.Slot])
                continue;
            _flagCodes[member.Slot] = member.Flag;
            _flags[member.Slot] = flags != null && !string.IsNullOrEmpty(member.Flag) ? flags.Find(member.Flag) : null;
            if (!string.IsNullOrEmpty(member.Flag))
                _log.LogInfo($"Game netcode: slot {member.Slot} ({member.Name}) flies the flag {member.Flag}{(_flags[member.Slot] == null ? ", which this game doesn't have" : "")}");
        }
    }

    public const int PlateSize = 0x38;

    // the same steps as the game's own GetNamePlates, on the mod's session. plates are written in place, interop can't hand a struct with references back to a list
    public unsafe void CollectNamePlates(Il2CppSystem.Collections.Generic.List<NetNamePlate> into)
    {
        var onFoot = _avatars.CollectNamePlates(_seen, into);
        var kept = into.Count;
        _cars.CollectNamePlates(into);
        var items = (byte*)(*(IntPtr*)(into.Pointer + 2 * IntPtr.Size)) + 4 * IntPtr.Size;
        for (var index = kept; index < into.Count; index++)
        {
            var plate = items + index * PlateSize;
            if (*plate < 64 && (onFoot & 1UL << *plate) != 0)
                continue;
            if (kept != index)
                Buffer.MemoryCopy(plate, items + kept * PlateSize, PlateSize, PlateSize);
            kept++;
        }
        if (kept < into.Count)
            into.RemoveRange(kept, into.Count - kept);
        for (var index = 0; index < kept; index++)
        {
            var plate = items + index * PlateSize;
            var slot = Slot(*plate);
            // out on the road the name goes with the walker, like the game does it in a PA
            var head = Walk?.HeadOf(_avatars, *plate);
            if (head != null)
            {
                *(IntPtr*)(plate + 0x20) = IntPtr.Zero;
                *(IntPtr*)(plate + 0x28) = head.Pointer;
            }
            var hasCar = *(IntPtr*)(plate + 0x20) != IntPtr.Zero;
            var flag = *plate < _flags.Length ? _flags[*plate] : null;
            *(IntPtr*)(plate + 0x10) = flag != null ? flag.Pointer : IntPtr.Zero;
            plate[0x18] = StaffOf(*plate);
            plate[0x31] = (byte)(hasCar && _cars.IsInMeetspot(slot) ? 1 : 0);
            plate[0x32] = (byte)(_places.Get(_seen, slot).Place == PlayerPlace.TimeTrial ? 1 : 0);
            plate[0x30] = (byte)(!hasCar ? NamePlateGhost.None : View.Across(slot.Value) ? NamePlateGhost.Temporary : _cars.Collisions.IsBlockedBy(slot) ? NamePlateGhost.OffBy : _cars.Collisions.IsGhost(slot) ? NamePlateGhost.Temporary : NamePlateGhost.None);
        }
    }

    public string Health()
    {
        var text = $"{_sent} game packets out ({Counts(_outByType)}), {_in} in ({Counts(_inByType)}), {_ignored} ignored, clock {(_clock.IsSynced ? $"synced, rtt {_clock.Rtt * 1000:F0} ms, best {_clock.BestRtt * 1000:F0} ms" : "not synced")}";
        _sent = _in = _ignored = 0;
        Array.Clear(_inByType);
        Array.Clear(_outByType);
        return text + " || " + Debug();
    }

    // what the game goes by when it switches contact off for a player whose car arrives late or with holes
    public string Links()
    {
        var now = _clock.SessionTime(Time.realtimeSinceStartupAsDouble);
        var text = "";
        foreach (var slot in _session.Slots)
        {
            var held = slot != _me && slot < _cars.netCars_.Length ? _cars.netCars_[slot] : null;
            if (held == null || !held.HasState || held.Interpolator == null)
                continue;
            var playback = held.Interpolator;
            text += string.Format(CultureInfo.InvariantCulture, "{0}{1}: {2:0}% of their car states missing here, {3:0}% of mine missing there, newest {4:0} ms old, played {5:0} ms back{6}{7}{8}",
                text.Length > 0 ? "; " : "", _session.NameOf(slot), held.ReportedLoss, _cars.pacer_.LossOf(Slot(slot)), (now - playback.NewestTime) * 1000, playback.Delay * 1000,
                playback.IsStale ? ", stale" : "", playback.IsExtrapolating ? ", guessing ahead" : "", held.Ghosted ? ", no contact" : "");
        }
        return text.Length > 0 ? text : "nobody's car in reach";
    }

    // without a drawn car the game's map arrow jumps to each state as it comes in, twice a second beyond 500 m
    public bool TryMapPose(byte slot, out Vector3 position, out Vector3 forward)
    {
        position = forward = default;
        var held = Running && _clock.IsSynced && slot < _cars.netCars_.Length ? _cars.netCars_[slot] : null;
        var origin = PlanetJem.Core.FloatingOrigin.FloatingOriginManager.Instance;
        if (held?.Interpolator == null || held.IsParked || origin == null || held.Car != null && held.Car.gameObject.activeInHierarchy)
            return false;
        if (!held.Interpolator.Sample(_clock.SessionTime(Time.realtimeSinceStartupAsDouble), out var state))
            return false;
        position = NetMeetspots.ToLocal(state.Position, origin.AccumulatedOriginOffset);
        forward = new Quaternion(state.Rotation.X, state.Rotation.Y, state.Rotation.Z, state.Rotation.W) * Vector3.forward;
        forward.y = 0f;
        forward = forward.sqrMagnitude > 0.0001f ? forward.normalized : Vector3.forward;
        return true;
    }

    public string Voice(byte slot)
    {
        var held = Running && slot < _cars.netCars_.Length ? _cars.netCars_[slot] : null;
        var car = held?.Car;
        if (car == null)
            return "no car";
        var word = held.shown_;
        var sources = car.GetComponentsInChildren<AudioSource>(true);
        var playing = 0;
        var loudest = 0f;
        foreach (var source in sources)
        {
            if (!source.isPlaying || source.mute)
                continue;
            playing++;
            loudest = Mathf.Max(loudest, source.volume);
        }
        var voices = _cars.voices_;
        var newest = default(PlanetJem.Net.CarState);
        var has = held.Interpolator != null && held.Interpolator.TryGetNewest(out newest, out _, 0.1);
        return string.Format(CultureInfo.InvariantCulture, "{0}, tier {1}, engine {2}, rpm {3:0} (shown state {4:0}, newest state {14}), gas {5:0.00} (shown state {6:0.00}, newest state {15}), fuel {7:0.00}, gear {8}, {9} by the game's pick of {10} cars, {11} of {12} sound sources playing, loudest {13:0.00}",
            held.IsPhysics ? "real body" : "placed car", held.Tier, car.engineRunning ? "running" : "off", car.engineRPM, word.Rpm, car.gasInput, word.Gas, car.fuelInput, car.currentGear,
            voices.audible_[slot] ? "heard" : "not heard", voices.AudibleCount, playing, sources.Length, loudest,
            has ? newest.Rpm.ToString("0", CultureInfo.InvariantCulture) : "none", has ? newest.Gas.ToString("0.00", CultureInfo.InvariantCulture) : "none");
    }

    public void RankCars()
    {
        var origin = PlanetJem.Core.FloatingOrigin.FloatingOriginManager.Instance;
        if (_jumpsFailed || !_clock.IsSynced || origin == null)
            return;
        try
        {
            _jumps.Rank(_cars, _session, _me, _clock.SessionTime(Time.realtimeSinceStartupAsDouble), origin.AccumulatedOriginOffset);
        }
        catch (Exception e)
        {
            _log.LogError($"Car glide failed: {e}");
            _jumpsFailed = true;
        }
    }

    public string Cars() => _jumpsFailed ? "leap log failed" : _jumps.Health(_session, _cars);

    private static string Counts(int[] byType)
    {
        var text = "";
        for (var type = 0; type < byType.Length; type++)
        {
            if (byType[type] > 0)
                text += $"{(text.Length > 0 ? ", " : "")}{(NetMessageType)type} {byType[type]}";
        }
        return text.Length > 0 ? text : "none";
    }

    // once a second: cars coming and going, hits and ghosting, the world, each written to the log when it changes
    private string _raceSeen = "none";
    private bool _raceTold;

    private void WatchRace()
    {
        var race = NetSystem.CurrentPlayerRace;
        var text = race == null ? "none"
            : $"#{race.Id} with {race.OtherName} (slot {race.Other.Value}), {(race.IsChallenger ? "my challenge" : "their challenge")}{(race.FromPhone ? " by phone" : "")}, step {race.Step}, {race.Race} x{race.Rounds}, bet {race.Bet}, "
                + $"traffic {race.Traffic}, collisions {race.Collisions}, offers {race.Offers}, jumps {race.Jumps}{(race.OtherGone ? ", other left" : "")}{(race.OtherForfeited ? ", other forfeited" : "")}";
        var racing = race is { Step: PlayerRaceStep.Racing };
        if (racing && !_raceTold)
        {
            RaceRank.Started(race.Other.Value);
            GameHooks.Race?.Invoke(GameRaceStage.Started, race.Other.Value, (int)race.Race, race.Bet, Protocol.NoSlot);
        }
        _raceTold = racing;
        if (text == _raceSeen)
            return;
        _raceSeen = text;
        _log.LogInfo($"Game netcode race: {text}");
    }

    private string Phase(byte slot)
    {
        var held = slot < _cars.netCars_.Length ? _cars.netCars_[slot] : null;
        if (held == null)
            return "none";
        var car = _cars.ShownCarOf(Slot(slot));
        if (car != null && car.gameObject.activeInHierarchy)
            return "shown";
        if (held.Car == null)
            return held.Spawning ? "loading" : held.SpawnFailed ? "failed to load" : "not loaded";
        if (!held.HasState)
            return "waiting for its first state";
        if (held.RaceHidden)
            return "hidden by a race";
        if (held.MeetspotCensored)
            return "hidden by the meetspot";
        if ((held.shown_.Flags & CarStateFlags.Placing) != 0)
            return "being placed by its player";
        return $"out of view, tier {held.Tier}";
    }

    // every step of another player's car on its way to the screen, with how long the step before took
    private void WatchPhases(double now)
    {
        if (now < _nextPhase)
            return;
        _nextPhase = now + 0.1;
        foreach (var slot in _session.Slots)
        {
            if (slot == _me)
                continue;
            var phase = $"{_places.Get(_seen, Slot(slot)).Place}, car {Phase(slot)}";
            if (phase == _phase[slot])
                continue;
            _log.LogInfo($"Game netcode: {DateTime.Now:HH:mm:ss.f} slot {slot} ({_session.NameOf(slot)}) {phase}{(_phase[slot] == null ? "" : $", {now - _phaseAt[slot]:0.0} s after \"{_phase[slot]}\"")}");
            _phase[slot] = phase;
            _phaseAt[slot] = now;
        }
    }

    private bool _inPa;
    private double _leftPaAt;
    private int _leftPaTold;

    // where the game set the car down after a PA, and who stands how close
    private void WatchLanding(double now)
    {
        var god = GodConstant.Instance;
        if (god == null)
            return;
        var inPa = god.scene_currentType == GodConstant.Scene_currentType.MEETSPOT;
        if (_inPa && !inPa)
        {
            _leftPaAt = now;
            _leftPaTold = 0;
        }
        _inPa = inPa;
        if (inPa || _leftPaAt == 0 || _leftPaTold >= 2 || now < _leftPaAt + (_leftPaTold == 0 ? 1.5 : 8.0))
            return;
        _leftPaTold++;
        var own = god.playerCar;
        if (own == null)
            return;
        var at = own.transform.position;
        var text = string.Format(CultureInfo.InvariantCulture, "Game netcode: {0} after leaving the PA my car stands at ({1:0.0}, {2:0.0}, {3:0.0}) facing {4:0}", _leftPaTold == 1 ? "1.5 s" : "8 s", at.x, at.y, at.z, own.transform.eulerAngles.y);
        var spots = _cars.meetspots_;
        if (spots != null && spots.hasLastParked_)
        {
            var mine = spots.lastParked_;
            text += string.Format(CultureInfo.InvariantCulture, ", my PA place was ({0:0.0}, {1:0.0}, {2:0.0}) since {3}", mine.Pose.Position.X, mine.Pose.Position.Y, mine.Pose.Position.Z, mine.ParkedAt);
        }
        foreach (var slot in _session.Slots)
        {
            if (slot == _me)
                continue;
            var car = _cars.ShownCarOf(Slot(slot));
            var held = slot < _cars.netCars_.Length ? _cars.netCars_[slot] : null;
            if (car == null)
            {
                text += $" | slot {slot} ({_session.NameOf(slot)}) no car shown";
                continue;
            }
            var to = car.transform.position;
            var apart = Vector3.Distance(at, to);
            text += string.Format(CultureInfo.InvariantCulture, " | slot {0} ({1}) {2}{3} at ({4:0.0}, {5:0.0}, {6:0.0}) facing {7:0}, {8:0.0} m away{9}", slot, _session.NameOf(slot), held != null && held.IsParked ? "parked" : "driving", car.gameObject.activeInHierarchy ? "" : ", hidden", to.x, to.y, to.z, car.transform.eulerAngles.y, apart, apart < 3f && car.gameObject.activeInHierarchy ? ", INSIDE EACH OTHER" : "");
            if (_cars.meetspots_ != null && _cars.meetspots_.TryGetPresence(slot, out _, out var spot, out var pose))
                text += string.Format(CultureInfo.InvariantCulture, ", in meetspot {0} at ({1:0.0}, {2:0.0}, {3:0.0}) by its last word", spot, pose.Position.X, pose.Position.Y, pose.Position.Z);
            if (spots != null && slot < spots.shown_.Length && slot < spots.spotPositions_.Length)
            {
                var bay = spots.spotPositions_[slot];
                text += string.Format(CultureInfo.InvariantCulture, ", bay {0} ({1:0.0}, {2:0.0}, {3:0.0})", spots.shown_[slot] ? "kept" : "not kept", bay.x, bay.y, bay.z);
            }
        }
        _log.LogInfo(text);
    }

    private void Watch(double now)
    {
        WatchPhases(now);
        WatchLanding(now);
        if (now < _nextWatch)
            return;
        _nextWatch = now + 1.0;
        WatchRace();
        foreach (var slot in _session.Slots)
        {
            if (slot == _me)
                continue;
            var car = _cars.ShownCarOf(Slot(slot));
            var shown = car != null && car.gameObject.activeInHierarchy;
            if (shown == _carSeen[slot])
                continue;
            _carSeen[slot] = shown;
            _log.LogInfo(shown ? $"Game netcode: car of slot {slot} ({_session.NameOf(slot)}) shown, {car.name} at {car.transform.position}" : $"Game netcode: car of slot {slot} ({_session.NameOf(slot)}) no longer shown");
        }
        foreach (var slot in _session.Slots)
        {
            if (slot == _me)
                continue;
            var walker = _avatars.remotes_[slot]?.Avatar;
            var shown = walker != null && walker.gameObject.activeInHierarchy;
            if (shown == _walkerSeen[slot])
                continue;
            _walkerSeen[slot] = shown;
            _log.LogInfo(shown ? $"Game netcode: slot {slot} ({_session.NameOf(slot)}) shown on foot as {Model(walker.ModelId)} at {walker.transform.position}" : $"Game netcode: slot {slot} ({_session.NameOf(slot)}) no longer shown on foot");
        }
        Note(ref _hits, _cars.HitStatus, "hits");
        Note(ref _collisions, _cars.CollisionStatus, "collisions");
        // without the clock of day, that part moves every minute
        Note(ref _worldLine, System.Text.RegularExpressions.Regex.Replace(_world.Status ?? "", @"\b\d{1,2}:\d{2}\b", "--:--"), "world");
    }

    private void Note(ref string last, string now, string what)
    {
        if (now == last)
            return;
        last = now;
        _log.LogInfo($"Game netcode {what}: {now}");
    }

    public void Sync(RoomInfo room, byte me)
    {
        if (_broken)
            return;
        try
        {
            var mine = room?.Member(me);
            if (room == null || room.Max == 0 || mine is not { Native: true } || room.GameOwner == Protocol.NoSlot)
            {
                Stop();
                return;
            }
            if (_session != null && _room != room.Code)
                Stop();
            var now = Time.realtimeSinceStartupAsDouble;
            var late = _session != null;
            if (_session == null)
            {
                _session = ModSession.Create(Ship);
                _seen = _session.Cast<ISession>();
                // the game's own instances, so its traffic spawner, props and hud find the same cars the mod feeds
                var net = PlanetJem.Core.GameMaster.Net;
                _cars = net?.cars_ ?? new NetCars();
                _world = net?.world_ ?? new NetWorld();
                _props = net?.props_ ?? new NetProps();
                _traffic = net?.traffic_ ?? new NetTraffic();
                _rooms = net?.meetspotRooms_ ?? new NetMeetspotRooms();
                _avatars = net?.avatars_ ?? new NetAvatars();
                _places = net?.places_ ?? new NetPlaces();
                _races = net?.races_ ?? new NetRaces();
                net?.ConfigureRaces();
                _clock = net?.Clock ?? new SessionClock();
                _clock.Reset();
                _cars.Clear();
                _props.Enable(_seen);
                WireProps();
                _traffic.Enable(_seen, _cars);
                _writer = new NetWriter(64);
                _room = room.Code;
                _owner = Protocol.NoSlot;
                _log.LogInfo($"Game netcode on in room {(room.Code.Length == 0 ? "HUB" : room.Code)}");
            }
            _me = me;
            _session.SetSlots(me, room.GameOwner);
            if (_owner != room.GameOwner)
            {
                var first = _owner == Protocol.NoSlot;
                _owner = room.GameOwner;
                if (_owner != me)
                    _clock.Resync();
                else if (first)
                    _clock.StartAsOwner(now);
                else
                    _clock.TakeOver();
                if (!first)
                {
                    _world.OnOwnerChanged(_seen);
                    _rooms.OnOwnerChanged(_seen);
                }
                _log.LogInfo($"Game netcode: {(_owner == me ? "this game keeps the clock" : $"slot {_owner} keeps the clock")}");
            }

            Room = room;
            ReadFlags(room);
            Announce(room, me, late);
            _gone.Clear();
            foreach (var slot in _session.Slots)
            {
                if (room.Member(slot) is not { Native: true })
                    _gone.Add(slot);
            }
            foreach (var slot in _gone)
            {
                _log.LogInfo($"Game netcode: slot {slot} ({_session.NameOf(slot)}) left the session");
                _carSeen[slot] = false;
                _phase[slot] = null;
                _walkerSeen[slot] = false;
                _firsts.RemoveWhere(key => key >> 8 == slot);
                var left = _session.Remove(slot);
                if (slot == me)
                    continue;
                _cars.OnMemberLeft(left);
                View.Forget(slot);
                Beside.Gone(slot);
                _props.OnMemberLeft(left);
                _traffic.OnMemberLeft(left);
                _rooms.OnMemberLeft(left);
                _avatars.OnMemberLeft(left);
                Walk?.Gone(slot);
                _places.OnMemberLeft(left);
                _races.OnMemberLeft(left);
            }
            foreach (var member in room.Members)
            {
                if (!member.Native || _session.Has(member.Slot))
                    continue;
                var joined = _session.Add(member.Slot, member.Name, late);
                _log.LogInfo($"Game netcode: slot {member.Slot} ({member.Name}) in the session{(member.Slot == me ? ", that's me" : late ? ", joined after me" : ", was here before me")}");
                if (member.Slot == me)
                    continue;
                _cars.OnMemberJoined(_seen, joined);
                _world.OnMemberJoined(_seen, joined);
                _props.OnMemberJoined(_seen, joined);
                _rooms.OnMemberJoined(_seen, joined);
                _avatars.OnMemberJoined(_seen, joined);
                _places.OnMemberJoined(_seen, joined);
                _races.OnMemberJoined(_seen, joined);
            }
            _session.SetRoom(room.Members.Select(m => (m.Slot, m.Name)));
        }
        catch (Exception e)
        {
            Break(e);
        }
    }

    public void Stop(bool serverGone = false)
    {
        if (_session == null)
            return;
        if (serverGone)
            GameHooks.VoidRace();
        _jumps.Clear();
        _stands?.Clear();
        _lamps?.Clear();
        CarRevs.Clear();
        View.Reset();
        try
        {
            _races.Clear();
            _places.Clear();
            _avatars.Clear();
            _rooms.Clear();
            _traffic.Clear();
            _props.Clear();
            _world.Clear();
            _cars.Clear();
        }
        catch (Exception e)
        {
            _log.LogError($"Game netcode: clearing up failed: {e}");
        }
        _session = null;
        _seen = null;
        _cars = null;
        _world = null;
        _props = null;
        _traffic = null;
        _rooms = null;
        _avatars = null;
        _places = null;
        _races = null;
        _clock = null;
        Array.Clear(_carSeen);
        Array.Clear(_phase);
        Array.Clear(_flags);
        Array.Clear(_flagCodes);
        Array.Clear(_staff);
        _here.Clear();
        Room = null;
        Array.Clear(_walkerSeen);
        _firsts.Clear();
        _hits = _collisions = _worldLine = "";
        _log.LogInfo("Game netcode off");
    }

    public void Tick(float deltaTime)
    {
        if (!Running)
            return;
        try
        {
            var now = Time.realtimeSinceStartupAsDouble;
            _clock.Update(now);
            Watch(now);
            if (_owner != _me && _clock.ShouldPing(now))
            {
                _clock.OnPingSent(now);
                _writer.Reset();
                new PingMessage { LocalTime = SessionClock.ToMs(now) }.Write(_writer);
                _session.SendTo(Slot(_owner), _writer.Data, NetChannel.State);
            }
            var synced = _clock.IsSynced;
            var session = _clock.SessionTime(now);
            if (synced)
            {
                View.Tick(_cars);
                Beside.Prepare(_cars, session);
                _cars.Tick(_seen, session, deltaTime);
                Beside.Tick(_cars);
            }
            _world.Tick(_seen, session, synced, _owner == _me);
            _rooms.Tick(_seen, now);
            if (synced)
            {
                _props.Tick(_seen, session, deltaTime);
                _traffic.Tick(_seen, session, deltaTime);
            }
            if (Walk != null && Walk.Draw(_avatars, now))
                _avatars.TickSend(_seen, now, session);
            else
                _avatars.Tick(_seen, now, session);
            _places.Tick(_seen);
            _races.Tick();
        }
        catch (Exception e)
        {
            Break(e);
        }
        try
        {
            var origin = PlanetJem.Core.FloatingOrigin.FloatingOriginManager.Instance;
            if (_clock.IsSynced && origin != null)
            {
                CarRevs.Tick(_cars, _session, _me);
                _jumps.Tick(_cars, _session, _me, _clock.SessionTime(Time.realtimeSinceStartupAsDouble), origin.AccumulatedOriginOffset, _raceSeen == "none" ? "no race" : "in a race");
            }
        }
        catch (Exception e)
        {
            if (!_jumpsFailed)
                _log.LogError($"Car leap log failed: {e}");
            _jumpsFailed = true;
        }
        try
        {
            if (_clock.IsSynced && !_standsFailed)
                (_stands ??= new TrafficStands(_log)).Tick(_traffic, _session);
        }
        catch (Exception e)
        {
            _log.LogError($"Standing traffic log failed: {e}");
            _standsFailed = true;
        }
        try
        {
            if (_clock.IsSynced && !_lampsFailed)
                (_lamps ??= new LampLog(_log)).Tick(_cars, _session);
        }
        catch (Exception e)
        {
            _log.LogError($"Rear light log failed: {e}");
            _lampsFailed = true;
        }
        try
        {
            _bays ??= new BayClear(_log);
            if (_bays.Due)
            {
                foreach (var slot in _session.Slots)
                    if (slot != _me)
                        _bays.Cars.Add((slot, _cars.ShownCarOf(Slot(slot)), _session.NameOf(slot)));
                OtherCars?.Invoke(_bays.Cars);
                WireProps();
                var spots = _cars.meetspots_;
                var origin = PlanetJem.Core.FloatingOrigin.FloatingOriginManager.Instance;
                if (spots != null && origin != null)
                    foreach (var slot in _session.Slots)
                        if (slot != _me && slot < _cars.netCars_.Length && _cars.netCars_[slot] != null && _cars.netCars_[slot].IsParked && spots.TryGetPresence(slot, out _, out _, out var pose))
                            _bays.Parked.Add((slot, NetMeetspots.ToLocal(pose.Position, origin.AccumulatedOriginOffset), _session.NameOf(slot)));
                _bays.Tick(spots);
            }
        }
        catch (Exception e)
        {
            if (!_baysFailed)
                _log.LogError($"PA bay clearing failed: {e}");
            _baysFailed = true;
        }
    }

    public void FixedTick(bool dynamicHits)
    {
        if (!Running || !_clock.IsSynced || Time.timeScale <= 0f)
            return;
        try
        {
            _cars.Collisions.Dynamic = dynamicHits;
            _cars.FixedTick(_seen, _clock.SessionTime(Time.realtimeSinceStartupAsDouble));
            _props.FixedTick();
            _traffic.FixedTick();
        }
        catch (Exception e)
        {
            Break(e);
        }
    }

    public unsafe void Receive(byte from, byte channel, byte[] data, int offset, int length)
    {
        if (!Running || length < 1 || !_session.Has(from) || from == _me)
            return;
        _in++;
        _inByType[data[offset]]++;
        if (_firsts.Add(from << 8 | data[offset]))
            _log.LogInfo($"Game netcode: first {(NetMessageType)data[offset]} from slot {from} ({_session.NameOf(from)}), {length} bytes");
        try
        {
            if (data[offset] == FreeWalk.Packet)
            {
                Walk?.Read(from, data, offset, length);
                return;
            }
            fixed (byte* start = &data[offset])
            {
                if ((NetMessageType)start[0] is NetMessageType.CarState or NetMessageType.CarSpawn)
                    View.Read(from, (NetMessageType)start[0], start, length);
                if (Beside.Withhold(from, (NetMessageType)start[0]))
                    return;
                var reader = new NetReader(new Il2CppSystem.ReadOnlySpan<byte>(start, length));
                var type = (NetMessageType)reader.ReadByte();
                var now = Time.realtimeSinceStartupAsDouble;
                var slot = Slot(from);
                switch (type)
                {
                    case NetMessageType.Ping:
                        if (_session.IsOwner && PingMessage.TryRead(ref reader, out var ping))
                        {
                            _writer.Reset();
                            new PongMessage { LocalTime = ping.LocalTime, SessionTime = _clock.SessionTimeMs(now) }.Write(_writer);
                            _session.SendTo(slot, _writer.Data, NetChannel.State);
                        }
                        break;
                    case NetMessageType.Pong:
                        if (from == _owner && PongMessage.TryRead(ref reader, out var pong))
                            _clock.OnPong(SessionClock.FromMs(pong.LocalTime), now, SessionClock.FromMs(pong.SessionTime));
                        break;
                    case NetMessageType.CarState:
                    case NetMessageType.CarSpawn:
                    case NetMessageType.CarDespawn:
                    case NetMessageType.Hit:
                    case NetMessageType.StateReport:
                    case NetMessageType.CollisionGhost:
                    case NetMessageType.MeetspotPresence:
                        _cars.OnMessage(_seen, slot, type, ref reader, _clock.SessionTime(now));
                        break;
                    case NetMessageType.WorldState:
                        _world.OnMessage(_seen, slot, ref reader, false);
                        break;
                    case NetMessageType.PropState:
                    case NetMessageType.PropTable:
                    case PropGone when PropGoneKnown:
                        _props.OnMessage(slot, type, ref reader);
                        break;
                    case NetMessageType.TrafficState:
                    case NetMessageType.TrafficGone:
                    case NetMessageType.TrafficHandoff:
                        _traffic.OnMessage(slot, type, ref reader);
                        break;
                    case NetMessageType.MeetspotRoom:
                    case NetMessageType.MeetspotRequest:
                    case NetMessageType.MeetspotReply:
                    case NetMessageType.MeetspotLeave:
                        _rooms.OnMessage(_seen, slot, type, ref reader);
                        break;
                    case NetMessageType.AvatarState:
                        _avatars.OnMessage(slot, ref reader, _clock.SessionTime(now));
                        break;
                    case NetMessageType.PlayerPlace:
                        _places.OnMessage(slot, ref reader);
                        break;
                    case NetMessageType.Race:
                        _races.OnMessage(_seen, slot, ref reader);
                        GameHooks.HoldFinish();
                        break;
                    default:
                        _ignored++;
                        break;
                }
            }
        }
        catch (Exception e)
        {
            _log.LogError($"Game netcode: a {(NetMessageType)data[offset]} of {length} bytes from slot {from} broke it");
            Break(e);
        }
    }

    private static PlayerSlot Slot(byte slot) => new(slot);

    public void SendWalk(byte[] data, int length, bool sure)
    {
        if (!Running)
            return;
        _sent++;
        _outByType[data[0]]++;
        _send(byte.MaxValue, (byte)(sure ? 1 : 0), data, length);
    }

    private void Ship(byte to, byte channel, IntPtr bytes, int length)
    {
        if (length > SendBuffer)
            return;
        System.Runtime.InteropServices.Marshal.Copy(bytes, _out, 0, length);
        _sent++;
        _outByType[_out[0]]++;
        _send(to, channel, _out, length);
    }

    private void Break(Exception e)
    {
        _log.LogError($"Game netcode failed, back to the mod's own cars: {e}");
        Stop();
        _broken = true;
    }
}
#endif
