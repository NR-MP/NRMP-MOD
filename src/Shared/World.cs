using System;
using System.Numerics;
using LiteNetLib.Utils;

namespace NightRunnersMP.Shared;

// what a room has to agree on that isn't a car. one game sets it, the server keeps it for whoever joins later
public struct WorldInfo
{
    public const int Size = 4 + 4 + 1 + 4;
    public const uint DayMs = 24 * 60 * 60 * 1000;
    public const float MaxScale = 1000f;

    // time of day, ms since midnight
    public uint TimeMs;
    // game seconds per real second, 0 = the clock stands still
    public float Scale;
    public byte Weather;
    public int Seed;

    public bool IsSane => TimeMs < DayMs && float.IsFinite(Scale) && Scale >= 0 && Scale <= MaxScale;

    public void Write(NetDataWriter w)
    {
        w.Put(TimeMs);
        w.Put(Scale);
        w.Put(Weather);
        w.Put(Seed);
    }

    public static WorldInfo Read(NetDataReader r) => new()
    {
        TimeMs = r.GetUInt(),
        Scale = r.GetFloat(),
        Weather = r.GetByte(),
        Seed = r.GetInt(),
    };

    public WorldInfo After(long ms) => this with { TimeMs = (uint)((TimeMs + (double)ms * Scale) % DayMs) };
}

// a cone, a barrier, anything loose a car can knock about. whoever hit it last moves it for everyone
public struct PropEntry
{
    public const int Size = 2 + 12 + 8 + 6 + 1;
    // a sequenced packet can't be split, this many fit the smallest mtu
    public const int MaxPerMessage = 32;
    public const int MaxPerRoom = 8192;
    public const byte RestingFlag = 1;

    public ushort Id;
    public Vector3 Position;
    public Quaternion Rotation;
    public Vector3 Velocity;
    public byte Flags;

    public bool IsSane => Sane.Position(Position);

    public void Write(NetDataWriter w)
    {
        w.Put(Id);
        w.Put(Position.X);
        w.Put(Position.Y);
        w.Put(Position.Z);
        w.Put(Pack(Rotation.X));
        w.Put(Pack(Rotation.Y));
        w.Put(Pack(Rotation.Z));
        w.Put(Pack(Rotation.W));
        w.Put(Speed(Velocity.X));
        w.Put(Speed(Velocity.Y));
        w.Put(Speed(Velocity.Z));
        w.Put(Flags);
    }

    public static PropEntry Read(NetDataReader r) => new()
    {
        Id = r.GetUShort(),
        Position = new Vector3(r.GetFloat(), r.GetFloat(), r.GetFloat()),
        Rotation = new Quaternion(r.GetShort() / (float)short.MaxValue, r.GetShort() / (float)short.MaxValue, r.GetShort() / (float)short.MaxValue, r.GetShort() / (float)short.MaxValue),
        Velocity = new Vector3(r.GetShort() / CarState.VelocityScale, r.GetShort() / CarState.VelocityScale, r.GetShort() / CarState.VelocityScale),
        Flags = r.GetByte(),
    };

    private static short Pack(float v) => (short)Math.Clamp(MathF.Round(v * short.MaxValue), short.MinValue, short.MaxValue);

    private static short Speed(float v) => (short)Math.Clamp(MathF.Round(v * CarState.VelocityScale), short.MinValue, short.MaxValue);
}

public static class Meetspots
{
    public const int MaxBays = 64;
    public const byte NoBay = 255;
}

public static class StateLoss
{
    public const byte Light = 5;
    public const byte Heavy = 15;
    public const byte Severe = 30;

    public static int Level(byte percent) => percent >= Severe ? 3 : percent >= Heavy ? 2 : percent >= Light ? 1 : 0;

    // a connection that's dropping packets gets fewer of them. the far cars give first, the ones next to me last
    public static int IntervalMs(int interval, int level) => level switch
    {
        0 => interval,
        1 => interval >= Relevance.FarIntervalMs ? interval * 2 : interval,
        2 => interval == 0 ? 50 : interval * 2,
        _ => interval == 0 ? 100 : interval * 3,
    };
}
