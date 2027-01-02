using System;
using System.Numerics;
using LiteNetLib.Utils;

namespace NightRunnersMP.Shared;

public static class Protocol
{
    // bump on any change to existing messages, server rejects mismatches. new types need no bump, both sides skip unknown ones
    public const ushort Version = 7;
    // older mods still get in, they just miss engine sound
    public const ushort OldestVersion = 4;
    public const int DefaultPort = 7777;
    public const int MaxPlayers = 32;
    // rooms made by players, version 7 games only. the default room stays at MaxPlayers, older games size their tables by it
    public const int MaxRoomPlayers = 64;
    public const int MinRoomPlayers = 2;
    public const ushort RoomsVersion = 7;
    public const int MaxRoomNameLength = 32;
    public const int RoomCodeLength = 6;
    public const int MaxBucketLength = 32;
    public const int MaxReasonLength = 64;
    public const int MaxAccountLength = 24;
    public const int MaxFlagLength = 2;
    public const int ChatHistory = 100;
    public const int HistoryShown = 8;
    public const int MaxTicketLength = 512;
    public const int MaxVersionLength = 16;
    public const byte NoSlot = 255;
    public const int MaxWager = 100000000;
    public const int MaxRaceCounters = 3;
    public const int MaxRaceJumps = 3;
    public const byte NoRacer = 255;
    public const int MaxNameLength = 24;
    public const int SendRateHz = 30;
    public const int MaxPaintBytes = 256;
    public const int MaxAvatarBytes = 32768;
    public const int AvatarSide = 64;
    public const int MaxChatLength = 200;
    public const int MaxBlobBytes = 4096;
    public const int MaxGameStateBytes = 1000;
    public const int MaxGamePacketBytes = 16384;
    public const byte GameChannels = 3;
    public const int MaxBlobKinds = 16;
    public const int MaxLiveryBytes = 8 * 1024 * 1024;
    public const int LiveryPartBytes = 16384;
    public const int LiveryHashBytes = 16;
    public const int MinCrewLength = 2;
    public const int MaxCrewLength = 16;
    public const int MaxCrewMembers = 64;
    public const int MaxSteamIdLength = 20;
}

public enum RaceEnd : byte
{
    Jumped,
    Quit,
    Left,
    Stalled,
}

public enum MsgType : byte
{
    Welcome = 1,
    PlayerJoined = 2,
    PlayerLeft = 3,
    CarState = 4,
    CarStateBatch = 5,
    SetCar = 6,
    CarChanged = 7,
    SetPaint = 8,
    CarPainted = 9,
    SetAvatar = 10,
    PlayerAvatar = 11,
    Chat = 12,
    ChatMessage = 13,
    Walk = 14,
    PlayerWalk = 15,
    SetBlob = 16,
    PlayerBlob = 17,
    Identify = 18,
    CrewCommand = 19,
    CrewList = 20,
    CrewNotice = 21,
    CrewChat = 22,
    CrewChatMessage = 23,
    RaceChallenge = 24,
    RaceOffer = 25,
    RaceAnswer = 26,
    RaceStart = 27,
    RaceCancelled = 28,
    RaceReady = 29,
    RaceGo = 30,
    RaceFinished = 31,
    RaceResult = 32,
    RaceCounter = 33,
    RaceStarted = 34,
    LiveryPart = 35,
    LiveryWant = 36,
    RaceJumped = 37,
    RaceRestage = 38,
    RaceEnded = 39,
    TrafficHello = 40,
    TrafficRole = 41,
    TrafficSpawn = 42,
    TrafficBatch = 43,
    TrafficGone = 44,
    Report = 45,
    CrewColours = 46,
    Account = 47,
    Queue = 48,
    Redirect = 49,
    RoomList = 50,
    Rooms = 51,
    RoomCreate = 52,
    RoomJoin = 53,
    RoomLeave = 54,
    RoomState = 55,
    RoomSet = 56,
    RoomAction = 57,
    VoteStart = 58,
    VoteCast = 59,
    VoteState = 60,
    ChatLine = 61,
    ChatHidden = 62,
    ChatMute = 63,
    ReportEx = 64,
    SetBlock = 65,
    Blocks = 66,
    FriendCommand = 67,
    Friends = 68,
    RecentPlayers = 69,
    Invites = 70,
    LiveryStatus = 71,
    LiveryRemoved = 72,
    Rep = 73,
    RewardClaim = 74,
    LeaderboardWant = 75,
    Leaderboard = 76,
    TrialTime = 77,
    Trials = 78,
    MeetspotRequest = 79,
    MeetspotReply = 80,
    MeetspotLeave = 81,
    MeetspotRoom = 82,
    MeetspotPresence = 83,
    WorldState = 84,
    PropState = 85,
    PropTable = 86,
    TrafficState = 87,
    TrafficHandoff = 88,
    CollisionGhost = 89,
    PlayerPlace = 90,
    StateReport = 91,
    RoomPings = 92,
    RaceInvite = 93,
    // CarStateBatch with the motion tail on every car, version 7 games get this one instead
    CarMotionBatch = 94,
    RoomRefused = 95,
    SignIn = 96,
    // the game's own packets between 3.4.6 players, passed on unread
    GamePacket = 97,
    // a race those packets ran. stage, rival slot, route, bet, winner slot, my time, at the start 1 = unranked (0.3.1 on)
    GameRace = 98,
    // the races going on in my room, with the bets on them
    LiveRaces = 110,
    // race id, slot i back, stake
    Bet = 111,
    BetSlip = 112,
    BetPaid = 113,
    // how the speakers of the room's earlier lines looked, just before those lines
    ChatLook = 114,
    // the part of the race a racer is in, to everyone else with the racer's slot in front
    RaceStage = 115,
    // every crew's rep and record and each member's, in the order of the crew list just before it
    CrewStats = 130,
    // action, crew name, route, bet, driver slots
    Battle = 131,
    BattleState = 132,
    // every crew's battle rating, my crew's last battles and what battles are like here
    CrewRatings = 133,
    // game to server: [StatBoard]
    StatsWant = 155,
    // server to game: [StatBoard][count]{StatEntry}, the top and then my own line when i'm not in it
    Stats = 156,
    // game to server: [ModsKind] then Mine: [count]{ModPiece}, Seen: [slot][key][have it all]. server to game: [slot][count]{ModPiece}
    CarMods = 160,
    // both ways: [RankKind] and its data
    RaceRank = 161,
    // server to game: [number][count]{name}. game to server: [number][time][count]{value}
    CarDetails = 162,
    // game to server, ranked servers only
    PcCode = 163,
    // game to server: [DriftBoard][score, 0 = only asking]. server to game: [DriftBoard][count]{StatEntry}
    Drift = 164,
}

public enum GameRaceStage : byte
{
    Started = 1,
    Ended = 2,
}

// stuff everyone should see, late joiners too. server stores and forwards blobs unread, new kind = no server change, no bump
public enum BlobKind : byte
{
    Build = 1,
    Stats = 2,
    Map = 3,
    // a car hit for one player, everyone gets it and only they use it
    Hit = 4,
    Hinges = 5,
    Ping = 6,
    Signals = 7,
    Duel = 8,
    // who i'm racing, empty when i'm not. spectators pick races from these
    Race = 9,
    // what the 3.2.x paint can't carry. goes next to SetPaint, old clients skip it
    Finish = 10,
    // crew byte + pool id of the figure i walk as, empty = any
    Character = 11,
    // who i borrow my head, hair, top, trousers and shoes from on foot, crew + model each, empty = as the game sends me
    Outfit = 12,
    // the pose i hold on foot, one byte, empty when i don't
    Pose = 13,
    // passenger rides: phase + the other's slot, empty when there's none
    Ride = 14,
    // the colour i picked for my name in chat, one byte, empty = by slot
    ChatColour = 15,
}

public static class Signal
{
    public const byte Horn = 1;
    public const byte Nos = 2;
    // watching someone else's race, my car isn't where my last state says
    public const byte Spectating = 4;
}

public enum DuelPhase : byte
{
    None,
    Offer,
    Accept,
    Go,
    Result,
}

// a flash to race out on the road. no server in it, both games read each other's blob. the challenger calls the go and the winner
public struct DuelState
{
    public const int Size = 1 + 1 + 8 + 1;

    public DuelPhase Phase;
    public byte Rival;
    // server clock ticks, each side moves it onto its own
    public long GoAt;
    public byte Winner;

    public byte[] Write()
    {
        var w = new NetDataWriter();
        w.Put((byte)Phase);
        w.Put(Rival);
        w.Put(GoAt);
        w.Put(Winner);
        return w.CopyData();
    }

    public static DuelState Read(byte[] blob)
    {
        if (blob == null || blob.Length < Size)
            return default;
        var r = new NetDataReader(blob);
        return new DuelState { Phase = (DuelPhase)r.GetByte(), Rival = r.GetByte(), GoAt = r.GetLong(), Winner = r.GetByte() };
    }
}

public enum RejectReason : byte
{
    BadRequest = 1,
    VersionMismatch = 2,
    WrongKey = 3,
    ServerFull = 4,
    NoRole = 5,
    Banned = 6,
    Replaced = 7,
    Kicked = 8,
    VotedOut = 9,
    VoteBanned = 10,
    RoomClosed = 11,
    Queued = 12,
    TermsNeeded = 13,
    AccountNeeded = 14,
    BadTicket = 15,
}

public struct ConnectRequest
{
    public ushort ProtocolVersion;
    public string JoinKey;
    public string Name;
    // version 7 on, older games stop after the name and land in the default room
    public bool HasExtras;
    public bool Browse;
    // runs the game's own netcode and takes GamePacket
    public bool Native;
    public string Flag;
    public ushort Terms;
    public string Room;
    public ulong Queue;
    // from the website, says which account this is. empty = guest
    public string Ticket;
    // empty = before 0.3.1
    public string Mod;

    private const byte BrowseBit = 1;
    private const byte NativeBit = 2;

    public void Write(NetDataWriter w)
    {
        w.Put(ProtocolVersion);
        w.Put(JoinKey ?? "");
        w.Put(Name ?? "");
        if (!HasExtras)
            return;
        w.Put((byte)((Browse ? BrowseBit : 0) | (Native ? NativeBit : 0)));
        w.Put(Flag ?? "");
        w.Put(Terms);
        w.Put(Room ?? "");
        w.Put(Queue);
        w.Put(Ticket ?? "");
        w.Put(Mod ?? "");
    }

    public static bool TryRead(NetDataReader r, out ConnectRequest request)
    {
        request = default;
        if (!r.TryGetUShort(out request.ProtocolVersion)) return false;
        if (!r.TryGetString(out request.JoinKey)) return false;
        if (!r.TryGetString(out request.Name)) return false;
        if (r.AvailableBytes == 0)
            return true;
        request.HasExtras = true;
        if (!r.TryGetByte(out var bits)) return false;
        request.Browse = (bits & BrowseBit) != 0;
        request.Native = (bits & NativeBit) != 0;
        if (!Wire.TryText(r, Protocol.MaxFlagLength, out request.Flag)) return false;
        if (!r.TryGetUShort(out request.Terms)) return false;
        if (!Wire.TryText(r, Protocol.RoomCodeLength, out request.Room)) return false;
        if (!r.TryGetULong(out request.Queue) || !Wire.TryText(r, Protocol.MaxTicketLength, out request.Ticket)) return false;
        return r.AvailableBytes == 0 || Wire.TryText(r, Protocol.MaxVersionLength, out request.Mod);
    }
}

// always true world coords, never floating origin ones
public struct CarState
{
    public const float VelocityScale = 100f;
    public const int Size = 4 + 2 + 12 + 8 + 6;
    public const int DriveSize = 11;
    private const byte ReverseBit = 0x80;

    public uint TimeMs;
    public ushort Scene;
    public Vector3 Position;
    public Quaternion Rotation;
    public Vector3 Velocity;
    public ushort Rpm;
    public byte Gas;
    public byte Gear;
    public sbyte Steer;
    public short FrontWheelRpm;
    public short RearWheelRpm;
    public byte Slip;
    public byte Smoke;
    public ushort Sequence;
    public Vector3 AngularVelocity;
    public byte Brake;
    public uint Flags;

    public const int MotionSize = 2 + 3 + 1 + 4;
    public const float AngularStep = 0.1f;

    public const uint HandbrakeFlag = 1;
    public const uint EngineFlag = 2;
    public const uint NosFlag = 4;
    public const uint LaunchFlag = 8;
    public const uint NeonFlag = 16;
    public const uint PlacingFlag = 32;
    public const uint JustPlacedFlag = 64;
    public const uint InteriorLightFlag = 128;
    public const uint AfkFlag = 256;
    public const uint StrobeFlag = 512;
    public const uint TrafficHeldFlag = 1024;
    public const uint SpinningLightFlag = 2048;

    public bool Afk => (Flags & AfkFlag) != 0;

    // after the drive data, version 7 games only
    public void WriteMotion(NetDataWriter w)
    {
        w.Put(Sequence);
        w.Put(PackAngular(AngularVelocity.X));
        w.Put(PackAngular(AngularVelocity.Y));
        w.Put(PackAngular(AngularVelocity.Z));
        w.Put(Brake);
        w.Put(Flags);
    }

    public void ReadMotion(NetDataReader r)
    {
        Sequence = r.GetUShort();
        AngularVelocity = new Vector3(r.GetSByte() * AngularStep, r.GetSByte() * AngularStep, r.GetSByte() * AngularStep);
        Brake = r.GetByte();
        Flags = r.GetUInt();
    }

    private static sbyte PackAngular(float v) => (sbyte)Math.Clamp(MathF.Round(v / AngularStep), sbyte.MinValue, sbyte.MaxValue);

    public const byte SmokeFront = 1;
    public const byte SmokeRear = 2;
    // rides in the smoke byte, older clients only look at the low bits
    public const byte SolidBit = 0x80;

    public bool Solid => (Smoke & SolidBit) != 0;

    public const byte LowBeamBit = 0x04;
    public const byte HighBeamBit = 0x08;
    public const byte BrakeBit = 0x10;
    private const int IndicatorShift = 5;
    private const byte IndicatorMask = 0x03;

    public bool LowBeam => (Smoke & LowBeamBit) != 0;
    public bool HighBeam => (Smoke & HighBeamBit) != 0;
    public bool Braking => (Smoke & BrakeBit) != 0;
    public int Indicators => (Smoke >> IndicatorShift) & IndicatorMask;

    public static byte PackLights(bool lowBeam, bool highBeam, bool braking, int indicators) =>
        (byte)((lowBeam ? LowBeamBit : 0) | (highBeam ? HighBeamBit : 0) | (braking ? BrakeBit : 0) | ((indicators & IndicatorMask) << IndicatorShift));

    public float FrontSlip => (Slip & 0x0F) / 15f;
    public float RearSlip => (Slip >> 4) / 15f;

    public static byte PackSlip(float front, float rear) => (byte)((int)(Math.Clamp(front, 0f, 1f) * 15f) | ((int)(Math.Clamp(rear, 0f, 1f) * 15f) << 4));

    public int GearNumber => Gear & ~ReverseBit;
    public bool Reverse => (Gear & ReverseBit) != 0;

    public static byte PackGear(int gear, bool reverse) => (byte)((gear & ~ReverseBit) | (reverse ? ReverseBit : 0));

    // kept off the end so a version 4 client still gets the packets it knows
    public void WriteDrive(NetDataWriter w)
    {
        w.Put(Rpm);
        w.Put(Gas);
        w.Put(Gear);
        w.Put(Steer);
        w.Put(FrontWheelRpm);
        w.Put(RearWheelRpm);
        w.Put(Slip);
        w.Put(Smoke);
    }

    public void ReadDrive(NetDataReader r)
    {
        Rpm = r.GetUShort();
        Gas = r.GetByte();
        Gear = r.GetByte();
        Steer = r.GetSByte();
        FrontWheelRpm = r.GetShort();
        RearWheelRpm = r.GetShort();
        Slip = r.GetByte();
        Smoke = r.GetByte();
    }

    public void Write(NetDataWriter w)
    {
        w.Put(TimeMs);
        w.Put(Scene);
        WritePose(w);
    }

    public void WritePose(NetDataWriter w)
    {
        w.Put(Position.X);
        w.Put(Position.Y);
        w.Put(Position.Z);
        w.Put(PackUnit(Rotation.X));
        w.Put(PackUnit(Rotation.Y));
        w.Put(PackUnit(Rotation.Z));
        w.Put(PackUnit(Rotation.W));
        w.Put(PackVelocity(Velocity.X));
        w.Put(PackVelocity(Velocity.Y));
        w.Put(PackVelocity(Velocity.Z));
    }

    public static CarState Read(NetDataReader r)
    {
        var timeMs = r.GetUInt();
        var scene = r.GetUShort();
        var s = ReadPose(r);
        s.TimeMs = timeMs;
        s.Scene = scene;
        return s;
    }

    public static CarState ReadPose(NetDataReader r)
    {
        var s = new CarState
        {
            Position = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
        };
        var rotation = new Quaternion(r.GetShort() / 32767f, r.GetShort() / 32767f, r.GetShort() / 32767f, r.GetShort() / 32767f);
        // all zeros would normalize to NaN and spin the car into nowhere
        s.Rotation = rotation.LengthSquared() > 0.25f ? Quaternion.Normalize(rotation) : Quaternion.Identity;
        s.Velocity = new Vector3(
            r.GetShort() / VelocityScale, r.GetShort() / VelocityScale, r.GetShort() / VelocityScale);
        return s;
    }

    // a real spot in the world, anything else is a broken or hostile sender
    public bool IsSane => Sane.Position(Position);

    private static short PackUnit(float v) => (short)(Math.Clamp(v, -1f, 1f) * 32767f);

    private static short PackVelocity(float v) =>
        (short)Math.Clamp(v * VelocityScale, short.MinValue, short.MaxValue);
}

// on foot at a stop. pos and yaw relative to the first space, a stop's place in the shifted world differs per client. stops sending = gone
public struct WalkState
{
    public const int Size = 2 + 12 + 4;

    public ushort Scene;
    public Vector3 Position;
    public float Yaw;

    public void Write(NetDataWriter w)
    {
        w.Put(Scene);
        w.Put(Position.X);
        w.Put(Position.Y);
        w.Put(Position.Z);
        w.Put(Yaw);
    }

    public bool IsSane => Sane.Position(Position) && float.IsFinite(Yaw);

    public static WalkState Read(NetDataReader r) => new()
    {
        Scene = r.GetUShort(),
        Position = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
        Yaw = r.GetFloat(),
    };
}

public static class Sane
{
    // the map is a few tens of km, true world coords never get near this
    public const float MaxCoordinate = 1e7f;

    public static bool Position(Vector3 p) =>
        float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z)
        && Math.Abs(p.X) < MaxCoordinate && Math.Abs(p.Y) < MaxCoordinate && Math.Abs(p.Z) < MaxCoordinate;
}

public static class SceneId
{
    // FNV-1a, string.GetHashCode differs per process
    public static ushort FromName(string name)
    {
        uint h = 2166136261;
        foreach (var c in name)
        {
            h ^= c;
            h *= 16777619;
        }
        return (ushort)(h ^ (h >> 16));
    }
}
