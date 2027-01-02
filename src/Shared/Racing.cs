using System.Collections.Generic;
using LiteNetLib.Utils;

namespace NightRunnersMP.Shared;

public static class RepRules
{
    public const int PerPrestige = 10000;
    public const int MaxPrestige = 10;
    public const int BetBase = 200000;
    public const int BetPerPrestige = 200000;
    public const int MaxGain = 300;
    // the same two can't farm each other, past this a race between them is for the money only
    public const int PairRacesPerDay = 10;
    public const int MaxRounds = 10;

    public static int BetLimit(int prestige) => BetBase + BetPerPrestige * prestige;

    public static int Gain(int wager) => wager <= 0 ? 0 : System.Math.Min(MaxGain, 50 + wager / 4000);

    public static int Loss(int wager) => Gain(wager) / 2;
}

public struct RepInfo
{
    public int Rep;
    public byte Prestige;
    // what the last race did, 0 when this is just the standing
    public int Change;
    public int BetLimit;
    // counted on the website's boards, not just this server's
    public bool Ranked;

    public void Write(NetDataWriter w)
    {
        w.Put(Rep);
        w.Put(Prestige);
        w.Put(Change);
        w.Put(BetLimit);
        w.Put(Ranked);
    }

    public static RepInfo Read(NetDataReader r) => new()
    {
        Rep = r.GetInt(),
        Prestige = r.GetByte(),
        Change = r.GetInt(),
        BetLimit = r.GetInt(),
        Ranked = r.GetBool(),
    };
}

public struct BoardEntry
{
    public ushort Rank;
    public string Account;
    public string Name;
    public int Rep;
    public byte Prestige;
    public int Wins;
    public int Losses;

    public void Write(NetDataWriter w)
    {
        w.Put(Rank);
        w.Put(Account ?? "");
        w.Put(Name ?? "");
        w.Put(Rep);
        w.Put(Prestige);
        w.Put(Wins);
        w.Put(Losses);
    }

    public static BoardEntry Read(NetDataReader r) => new()
    {
        Rank = r.GetUShort(),
        Account = r.GetString(),
        Name = r.GetString(),
        Rep = r.GetInt(),
        Prestige = r.GetByte(),
        Wins = r.GetInt(),
        Losses = r.GetInt(),
    };

    // the top of the board, then my own line when i'm not in it
    public static List<BoardEntry> ReadList(NetDataReader r)
    {
        var board = new List<BoardEntry>();
        for (var n = r.GetByte(); n > 0; n--)
            board.Add(Read(r));
        return board;
    }
}

public struct TrialEntry
{
    public ushort Rank;
    public string Account;
    public string Name;
    public int Ms;
    public int Car;

    public void Write(NetDataWriter w)
    {
        w.Put(Rank);
        w.Put(Account ?? "");
        w.Put(Name ?? "");
        w.Put(Ms);
        w.Put(Car);
    }

    public static TrialEntry Read(NetDataReader r) => new()
    {
        Rank = r.GetUShort(),
        Account = r.GetString(),
        Name = r.GetString(),
        Ms = r.GetInt(),
        Car = r.GetInt(),
    };
}

public sealed class TrialBoard
{
    public int Route;
    // my best, -1 = none yet
    public int Mine = -1;
    public List<TrialEntry> Top = new();

    public void Write(NetDataWriter w)
    {
        w.Put(Route);
        w.Put(Mine);
        w.Put((byte)Top.Count);
        foreach (var entry in Top)
            entry.Write(w);
    }

    public static TrialBoard Read(NetDataReader r)
    {
        var board = new TrialBoard { Route = r.GetInt(), Mine = r.GetInt() };
        for (var n = r.GetByte(); n > 0; n--)
            board.Top.Add(TrialEntry.Read(r));
        return board;
    }
}

public enum StatBoard : byte
{
    Wins = 0,
    Streak = 1,
    Earnings = 2,
}

public enum DriftBoard : byte
{
    HarunaRoom = 0,
    HarunaAllTime = 1,
    EbisuRoom = 2,
    EbisuAllTime = 3,
}

public struct StatEntry
{
    public ushort Rank;
    public string Account;
    public string Name;
    public int Value;
    // races driven, on every board
    public int Extra;

    public void Write(NetDataWriter w)
    {
        w.Put(Rank);
        w.Put(Account ?? "");
        w.Put(Name ?? "");
        w.Put(Value);
        w.Put(Extra);
    }

    public static StatEntry Read(NetDataReader r) => new()
    {
        Rank = r.GetUShort(),
        Account = r.GetString(),
        Name = r.GetString(),
        Value = r.GetInt(),
        Extra = r.GetInt(),
    };
}

public enum SeriesKind : byte
{
    // game to server: race this slot best of so many
    Invite = 1,
    // server to both: where the series stands, the next round starts by itself
    Round = 2,
    Result = 3,
    Off = 4,
}

public struct SeriesInfo
{
    public SeriesKind Kind;
    public byte Rival;
    public int RaceId;
    public int Wager;
    public byte Rounds;
    public byte Round;
    public byte Mine;
    public byte Theirs;

    public void Write(NetDataWriter w)
    {
        w.Put((byte)Kind);
        w.Put(Rival);
        w.Put(RaceId);
        w.Put(Wager);
        w.Put(Rounds);
        w.Put(Round);
        w.Put(Mine);
        w.Put(Theirs);
    }

    public const int Size = 1 + 1 + 4 + 4 + 4;

    public static SeriesInfo Read(NetDataReader r) => new()
    {
        Kind = (SeriesKind)r.GetByte(),
        Rival = r.GetByte(),
        RaceId = r.GetInt(),
        Wager = r.GetInt(),
        Rounds = r.GetByte(),
        Round = r.GetByte(),
        Mine = r.GetByte(),
        Theirs = r.GetByte(),
    };
}
