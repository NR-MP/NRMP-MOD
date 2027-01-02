using LiteNetLib.Utils;

namespace NightRunnersMP.Shared;

public enum RankKind : byte
{
    // game to server
    Want = 1,
    // game to server: [rival slot][unranked], the rival gets it with my slot
    Choice = 2,
    // server to game: [slot]{CarRank}
    Car = 3,
}

// the lowest one is shown
public enum RankCheck : byte
{
    None = 0,
    ModdedCar = 1,
    Mods = 2,
    Build = 3,
    Power = 4,
}

public readonly record struct CarRank(RankCheck Check, string Why)
{
    public const int MaxWhy = 120;
    public static readonly CarRank Fine = new(RankCheck.None, "");

    public bool Ranked => Check == RankCheck.None;

    public void Write(NetDataWriter writer)
    {
        writer.Put((byte)Check);
        writer.Put(Why.Length > MaxWhy ? Why.Substring(0, MaxWhy) : Why);
    }

    public static bool TryRead(NetDataReader reader, out CarRank rank)
    {
        rank = Fine;
        if (!reader.TryGetByte(out var check) || !Wire.TryText(reader, MaxWhy, out var why))
            return false;
        rank = new CarRank((RankCheck)check, why);
        return true;
    }
}
