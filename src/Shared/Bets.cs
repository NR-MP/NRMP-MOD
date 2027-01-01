using System.Collections.Generic;
using LiteNetLib.Utils;

namespace NightRunnersMP.Shared;

public static class BetRules
{
    public const int MinStake = 100;
    public const int MaxStake = 100000;
    public const int OpenSeconds = 60;
    public const int MaxLiveRaces = 32;
    public const int MaxNoteLength = 120;
}

public enum BetNote : byte
{
    Taken = 1,
    Refused = 2,
    Won = 3,
    Lost = 4,
    Refunded = 5,
}

// a race going on in my room that i can watch and, while it's open, bet on
public struct LiveRace
{
    public ushort Id;
    public byte First;
    public byte Second;
    public int Route;
    public int Wager;
    // seconds bets are still taken, 0 = closed
    public byte Open;
    public int FirstPool;
    public int SecondPool;
    // who i backed, NoSlot = nobody
    public byte Pick;
    public int Stake;

    public void Write(NetDataWriter w)
    {
        w.Put(Id);
        w.Put(First);
        w.Put(Second);
        w.Put(Route);
        w.Put(Wager);
        w.Put(Open);
        w.Put(FirstPool);
        w.Put(SecondPool);
        w.Put(Pick);
        w.Put(Stake);
    }

    public static List<LiveRace> ReadList(NetDataReader r)
    {
        var races = new List<LiveRace>();
        for (var n = r.GetByte(); n > 0; n--)
        {
            races.Add(new LiveRace
            {
                Id = r.GetUShort(), First = r.GetByte(), Second = r.GetByte(), Route = r.GetInt(), Wager = r.GetInt(), Open = r.GetByte(), FirstPool = r.GetInt(),
                SecondPool = r.GetInt(), Pick = r.GetByte(), Stake = r.GetInt(),
            });
        }
        return races;
    }
}

// what the server did with my bet. money only moves on the game's side when one of these says so
public struct BetSlip
{
    public BetNote Note;
    // 0 = no money in this one. anything else is acked once it's in the wallet, the server sends it again until then
    public long Pay;
    public int Amount;
    public string Text;

    public void Write(NetDataWriter w)
    {
        w.Put((byte)Note);
        w.Put(Pay);
        w.Put(Amount);
        w.Put(Text ?? "");
    }

    public static BetSlip Read(NetDataReader r) => new() { Note = (BetNote)r.GetByte(), Pay = r.GetLong(), Amount = r.GetInt(), Text = r.GetString() };
}

public enum WatchedStage : byte { None, Intro, Burnout, Countdown, Racing, Finish, Outro }

// the part of the race a racer's game is in. SoundIn = ms till the countdown sound starts, Extra = ms the light holds after it
public struct RaceNews
{
    public WatchedStage Stage;
    public byte Round;
    public int Route;
    public int SoundIn;
    public ushort Extra;
    public bool Second;

    // in a finish's or an outro's Extra, under it the wins, losses and wins needed at four bits each
    public const int ResultsFlag = 1 << 14;

    public bool Decided(out bool won)
    {
        int wins = Extra & 15, losses = Extra >> 4 & 15, needed = Extra >> 8 & 15;
        won = wins >= needed;
        return (Extra & ResultsFlag) != 0 && needed > 0 && (won || losses >= needed);
    }

    public void Write(NetDataWriter w)
    {
        w.Put((byte)Stage);
        w.Put(Round);
        w.Put(Route);
        w.Put(SoundIn);
        w.Put(Extra);
        w.Put(Second);
    }

    public static RaceNews Read(NetDataReader r) => new()
    {
        Stage = (WatchedStage)r.GetByte(), Round = r.GetByte(), Route = r.GetInt(), SoundIn = r.GetInt(), Extra = r.GetUShort(), Second = r.GetBool(),
    };
}
