using System.Collections.Generic;
using LiteNetLib.Utils;

namespace NightRunnersMP.Shared;

public enum CrewAction : byte
{
    Create = 1,
    Invite = 2,
    Accept = 3,
    Decline = 4,
    Leave = 5,
    Kick = 6,
    Colour = 7,
    Promote = 8,
    Disband = 9,
    Rename = 10,
}

public sealed class CrewMember
{
    public string SteamId = "";
    public string Name = "";

    // slot while online, else -1. set when the list goes out
    public int Slot = -1;

    // prestige counted in, from CrewStats
    public int Rep;
    public byte Prestige;
}

// lives on the server by name, outlasts everyone being offline. first member leads
public sealed class CrewInfo
{
    public string Name = "";
    public List<CrewMember> Members = new();
    public List<string> Invited = new();
    // 0xRRGGBB, 0 = none picked. not in the list message, older mods read that
    public int Colour;

    public int Rep;
    public int Wins;
    public int Losses;
    public bool HasStats;

    public static void WriteStats(NetDataWriter w, List<CrewInfo> crews)
    {
        w.Put((ushort)crews.Count);
        foreach (var crew in crews)
        {
            w.Put(crew.Name);
            w.Put(crew.Rep);
            w.Put(crew.Wins);
            w.Put(crew.Losses);
            w.Put((ushort)crew.Members.Count);
            foreach (var member in crew.Members)
            {
                w.Put(member.Rep);
                w.Put(member.Prestige);
            }
        }
    }

    // a list that changed since is left alone, its own stats follow
    public static void ReadStats(NetDataReader r, List<CrewInfo> crews)
    {
        for (var c = r.GetUShort(); c > 0; c--)
        {
            var name = r.GetString();
            var crew = crews.Find(known => known.Name == name);
            int rep = r.GetInt(), wins = r.GetInt(), losses = r.GetInt();
            var members = r.GetUShort();
            var fits = crew != null && crew.Members.Count == members;
            if (fits)
            {
                crew.Rep = rep;
                crew.Wins = wins;
                crew.Losses = losses;
                crew.HasStats = true;
            }
            for (var m = 0; m < members; m++)
            {
                var memberRep = r.GetInt();
                var prestige = r.GetByte();
                if (!fits)
                    continue;
                crew.Members[m].Rep = memberRep;
                crew.Members[m].Prestige = prestige;
            }
        }
    }

    public static void WriteColours(NetDataWriter w, List<CrewInfo> crews)
    {
        w.Put((ushort)crews.Count);
        foreach (var crew in crews)
        {
            w.Put(crew.Name);
            w.Put(crew.Colour);
        }
    }

    public static Dictionary<string, int> ReadColours(NetDataReader r)
    {
        var colours = new Dictionary<string, int>();
        for (var c = r.GetUShort(); c > 0; c--)
            colours[r.GetString()] = r.GetInt() & 0xFFFFFF;
        return colours;
    }

    public static bool TryParseColour(string hex, out int colour) =>
        int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out colour) && hex.Length == 6 && colour >= 0;

    public static void WriteList(NetDataWriter w, List<CrewInfo> crews)
    {
        w.Put((ushort)crews.Count);
        foreach (var crew in crews)
        {
            w.Put(crew.Name);
            w.Put((ushort)crew.Members.Count);
            foreach (var member in crew.Members)
            {
                w.Put(member.SteamId);
                w.Put(member.Name);
                w.Put((sbyte)member.Slot);
            }
            w.Put((ushort)crew.Invited.Count);
            foreach (var invited in crew.Invited)
                w.Put(invited);
        }
    }

    public static List<CrewInfo> ReadList(NetDataReader r)
    {
        var crews = new List<CrewInfo>();
        for (var c = r.GetUShort(); c > 0; c--)
        {
            var crew = new CrewInfo { Name = r.GetString() };
            for (var m = r.GetUShort(); m > 0; m--)
                crew.Members.Add(new CrewMember { SteamId = r.GetString(), Name = r.GetString(), Slot = r.GetSByte() });
            for (var i = r.GetUShort(); i > 0; i--)
                crew.Invited.Add(r.GetString());
            crews.Add(crew);
        }
        return crews;
    }
}
