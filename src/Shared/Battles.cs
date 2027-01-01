using System.Collections.Generic;
using LiteNetLib.Utils;

namespace NightRunnersMP.Shared;

public enum BattleAction : byte
{
    // the mod can run battles, nobody without it gets picked as a driver
    Hello,
    Offer,
    Accept,
    Decline,
    Cancel,
    Lock,
    Substitute,
    // my car's class and what it is, sent whenever either changes
    Car,
}

public enum BattleStage : byte
{
    None,
    Offered,
    LineUp,
    Between,
    Racing,
    Over,
}

public static class BattleRules
{
    public const int MinSize = 2;
    public const int MaxSize = 5;
    public const int StartRating = 1000;
    public const int WinRep = 100;
    public const int LossRep = 50;
    public const int CrewWinRep = 100;
    public const int History = 10;
    public const byte NoSide = 255;
    // a race nobody won
    public const byte Void = 2;
    // the game's SpecTier, C to X
    public const byte Classes = 6;
    public const byte Classless = 255;
    // not out with a car
    public const byte NoCar = 254;

    // MH_Sprint and MH_Battle routes, drags are over too fast to watch
    public static readonly int[] Routes = { 1, 2, 3, 4, 201, 202, 203, 204 };

    public static string ClassName(byte tier) => tier switch { 0 => "C", 1 => "B", 2 => "A", 3 => "S", 4 => "SS", 5 => "X", _ => "" };

    // what a challenger can pick on a server whose usual battle is this big
    public static bool Fits(int size, int usual) => size <= usual && size >= System.Math.Min(MinSize, usual);

    public static int Swing(int winner, int loser)
    {
        var expected = 1 / (1 + System.Math.Pow(10, (loser - winner) / 400.0));
        return System.Math.Clamp((int)System.Math.Round(40 * (1 - expected)), 4, 36);
    }
}

public sealed class BattleDriver
{
    public byte Slot = Protocol.NoSlot;
    public string Name = "";
    public byte Class = BattleRules.NoCar;
}

public sealed class BattleInfo
{
    public int Id;
    public BattleStage Stage;
    public ushort Left;
    public byte Size;
    public int Route;
    public int Bet;
    public byte Class = BattleRules.Classless;
    public byte Race;
    public bool Rated;
    public string Note = "";
    public byte Winner = BattleRules.NoSide;
    public readonly string[] Crews = { "", "" };
    public readonly int[] Ratings = new int[2];
    public readonly int[] Changes = new int[2];
    public readonly byte[] Score = new byte[2];
    public readonly bool[] Locked = new bool[2];
    public readonly bool[] Subbed = new bool[2];
    // empty while a line-up isn't mine to see
    public readonly List<BattleDriver>[] Drivers = { new(), new() };
    public readonly List<byte> Results = new();

    public void Write(NetDataWriter w)
    {
        w.Put(Id);
        w.Put((byte)Stage);
        w.Put(Left);
        w.Put(Size);
        w.Put(Route);
        w.Put(Bet);
        w.Put(Class);
        w.Put(Race);
        w.Put(Rated);
        w.Put(Note);
        w.Put(Winner);
        for (var side = 0; side < 2; side++)
        {
            w.Put(Crews[side]);
            w.Put(Ratings[side]);
            w.Put(Changes[side]);
            w.Put(Score[side]);
            w.Put(Locked[side]);
            w.Put(Subbed[side]);
            w.Put((byte)Drivers[side].Count);
            foreach (var driver in Drivers[side])
            {
                w.Put(driver.Slot);
                w.Put(driver.Name);
                w.Put(driver.Class);
            }
        }
        w.Put((byte)Results.Count);
        foreach (var result in Results)
            w.Put(result);
    }

    public static BattleInfo Read(NetDataReader r)
    {
        var battle = new BattleInfo
        {
            Id = r.GetInt(), Stage = (BattleStage)r.GetByte(), Left = r.GetUShort(), Size = r.GetByte(), Route = r.GetInt(), Bet = r.GetInt(),
            Class = r.GetByte(), Race = r.GetByte(), Rated = r.GetBool(), Note = r.GetString(), Winner = r.GetByte(),
        };
        for (var side = 0; side < 2; side++)
        {
            battle.Crews[side] = r.GetString();
            battle.Ratings[side] = r.GetInt();
            battle.Changes[side] = r.GetInt();
            battle.Score[side] = r.GetByte();
            battle.Locked[side] = r.GetBool();
            battle.Subbed[side] = r.GetBool();
            for (var d = r.GetByte(); d > 0; d--)
                battle.Drivers[side].Add(new BattleDriver { Slot = r.GetByte(), Name = r.GetString(), Class = r.GetByte() });
        }
        for (var i = r.GetByte(); i > 0; i--)
            battle.Results.Add(r.GetByte());
        return battle;
    }
}

public sealed class BattlePast
{
    public string Rival = "";
    public byte Won;
    public byte Lost;
    public bool Rated;
    public int Change;
    public byte Result;
}

public sealed class CrewRating
{
    public int Rating = BattleRules.StartRating;
    public int Wins;
    public int Losses;
}

public sealed class BattleBoard
{
    public bool On;
    public byte Size;
    public readonly Dictionary<string, CrewRating> Ratings = new();
    public readonly List<BattlePast> Past = new();

    public CrewRating Of(string crew) => Ratings.TryGetValue(crew, out var rating) ? rating : new CrewRating();

    public void Write(NetDataWriter w)
    {
        w.Put(On);
        w.Put(Size);
        w.Put((ushort)Ratings.Count);
        foreach (var (name, rating) in Ratings)
        {
            w.Put(name);
            w.Put(rating.Rating);
            w.Put(rating.Wins);
            w.Put(rating.Losses);
        }
        w.Put((byte)Past.Count);
        foreach (var past in Past)
        {
            w.Put(past.Rival);
            w.Put(past.Won);
            w.Put(past.Lost);
            w.Put(past.Rated);
            w.Put(past.Change);
            w.Put(past.Result);
        }
    }

    public static BattleBoard Read(NetDataReader r)
    {
        var board = new BattleBoard { On = r.GetBool(), Size = r.GetByte() };
        for (var i = r.GetUShort(); i > 0; i--)
            board.Ratings[r.GetString()] = new CrewRating { Rating = r.GetInt(), Wins = r.GetInt(), Losses = r.GetInt() };
        for (var i = r.GetByte(); i > 0; i--)
            board.Past.Add(new BattlePast { Rival = r.GetString(), Won = r.GetByte(), Lost = r.GetByte(), Rated = r.GetBool(), Change = r.GetInt(), Result = r.GetByte() });
        return board;
    }
}
