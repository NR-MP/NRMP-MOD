using System;
using System.Collections.Generic;
using LiteNetLib.Utils;

namespace NightRunnersMP.Shared;

public enum Staff : byte
{
    None,
    Admin,
    Moderator,
}

public enum CollisionMode : byte
{
    Dynamic,
    Classic,
}

public enum RoomField : byte
{
    Private = 1,
    Collision = 2,
    Name = 3,
    HandOver = 4,
}

public enum RoomDeed : byte
{
    Kick = 1,
    Ban = 2,
}

public enum RoomRefusal : byte
{
    NoSuchRoom = 1,
    Full = 2,
    Banned = 3,
    Kicked = 4,
    VotedOut = 5,
    VoteBanned = 6,
    Closed = 7,
    NotAllowed = 8,
    TooMany = 9,
    Idle = 10,
}

public enum VoteAction : byte
{
    Kick = 1,
    Ban = 2,
}

public enum VoteResult : byte
{
    Open,
    Passed,
    Failed,
}

public enum ReportKind : byte
{
    Player = 1,
    ChatLine = 2,
    Livery = 3,
    RoomName = 4,
    LeaderboardName = 5,
}

// what i don't want from one account. kept on the server so it follows me to another pc
public static class Block
{
    public const byte Name = 1;
    public const byte Collision = 2;
    public const byte Player = 4;
    public const byte Chat = 8;
    public const byte Livery = 16;
    public const byte TrustLivery = 32;
    public const byte All = 63;
}

public enum LiveryShow : byte
{
    Nobody,
    Friends,
    Everyone,
}

public enum LiveryVerdict : byte
{
    Ok,
    Refused,
    Removed,
}

public enum FriendAction : byte
{
    Request = 1,
    Accept = 2,
    Decline = 3,
    Cancel = 4,
    Remove = 5,
    Invite = 6,
    AcceptInvite = 7,
    DeclineInvite = 8,
    Recent = 9,
}

public struct AccountInfo
{
    public string Id;
    public string Name;
    public string Flag;
    public Staff Staff;
    public bool Guest;
    public ushort Terms;
    public byte MaxRoomPlayers;
    public long RestrictedUntil;
    public string Restriction;

    public void Write(NetDataWriter w)
    {
        w.Put(Id ?? "");
        w.Put(Name ?? "");
        w.Put(Flag ?? "");
        w.Put((byte)Staff);
        w.Put(Guest);
        w.Put(Terms);
        w.Put(MaxRoomPlayers);
        w.Put(RestrictedUntil);
        w.Put(Restriction ?? "");
    }

    public static AccountInfo Read(NetDataReader r) => new()
    {
        Id = r.GetString(),
        Name = r.GetString(),
        Flag = r.GetString(),
        Staff = (Staff)r.GetByte(),
        Guest = r.GetBool(),
        Terms = r.GetUShort(),
        MaxRoomPlayers = r.GetByte(),
        RestrictedUntil = r.GetLong(),
        Restriction = r.GetString(),
    };
}

// rides in the reject, the game comes back with the ticket after the wait
public struct QueuePlace
{
    public ulong Ticket;
    public ushort Position;
    public ushort Waiting;
    public ushort RetryAfter;

    public void Write(NetDataWriter w)
    {
        w.Put(Ticket);
        w.Put(Position);
        w.Put(Waiting);
        w.Put(RetryAfter);
    }

    public static QueuePlace Read(NetDataReader r) => new()
    {
        Ticket = r.GetULong(),
        Position = r.GetUShort(),
        Waiting = r.GetUShort(),
        RetryAfter = r.GetUShort(),
    };
}

public struct RoomEntry
{
    public string Code;
    public string Name;
    public byte Players;
    public byte Max;
    public byte Friends;

    public void Write(NetDataWriter w)
    {
        w.Put(Code);
        w.Put(Name);
        w.Put(Players);
        w.Put(Max);
        w.Put(Friends);
    }

    public static List<RoomEntry> ReadList(NetDataReader r)
    {
        var rooms = new List<RoomEntry>();
        for (var n = r.GetUShort(); n > 0; n--)
            rooms.Add(new RoomEntry { Code = r.GetString(), Name = r.GetString(), Players = r.GetByte(), Max = r.GetByte(), Friends = r.GetByte() });
        return rooms;
    }
}

public struct RoomWish
{
    public string Name;
    public byte Max;
    public bool Private;
    public CollisionMode Collision;
    public string Bucket;

    public void Write(NetDataWriter w)
    {
        w.Put(Name ?? "");
        w.Put(Max);
        w.Put(Private);
        w.Put((byte)Collision);
        w.Put(Bucket ?? "");
    }

    public static bool TryRead(NetDataReader r, out RoomWish wish)
    {
        wish = default;
        if (!Wire.TryText(r, Protocol.MaxRoomNameLength * 2, out wish.Name) || r.AvailableBytes < 3)
            return false;
        wish.Max = r.GetByte();
        wish.Private = r.GetBool();
        wish.Collision = (CollisionMode)r.GetByte();
        return Wire.TryText(r, Protocol.MaxBucketLength, out wish.Bucket) && wish.Collision <= CollisionMode.Classic;
    }
}

public struct RoomMember
{
    public byte Slot;
    public string Account;
    public string Name;
    public Staff Staff;
    public string Flag;
    public int Rep;
    public byte Prestige;
    public uint JoinedSeconds;
    public bool Native;

    public void Write(NetDataWriter w)
    {
        w.Put(Slot);
        w.Put(Account ?? "");
        w.Put(Name);
        w.Put((byte)Staff);
        w.Put(Flag ?? "");
        w.Put(Rep);
        w.Put(Prestige);
        w.Put(JoinedSeconds);
        w.Put(Native);
    }

    public static RoomMember Read(NetDataReader r) => new()
    {
        Slot = r.GetByte(),
        Account = r.GetString(),
        Name = r.GetString(),
        Staff = (Staff)r.GetByte(),
        Flag = r.GetString(),
        Rep = r.GetInt(),
        Prestige = r.GetByte(),
        JoinedSeconds = r.GetUInt(),
        Native = r.GetBool(),
    };
}

public sealed class RoomInfo
{
    public uint Version;
    public string Code = "";
    public string Name = "";
    public bool Private;
    public byte Max;
    // NoSlot in the default room, nobody runs that one
    public byte Host = Protocol.NoSlot;
    public byte Creator = Protocol.NoSlot;
    // whose game sets the clock and the meetspot racers. the host, or whoever has been in the longest
    public byte Arbiter = Protocol.NoSlot;
    // same for the game's own netcode, picked among the games that run it
    public byte GameOwner = Protocol.NoSlot;
    public byte You;
    public CollisionMode Collision;
    // each game owns traffic car by car and hands it on. off = the server picks one leader per group like before
    public bool TrafficOwners;
    // seconds until i'm thrown out for sitting still, -1 = no such rule
    public short IdleKickIn = -1;
    public List<RoomMember> Members = new();

    public void Write(NetDataWriter w)
    {
        w.Put(Version);
        w.Put(Code);
        w.Put(Name);
        w.Put(Private);
        w.Put(Max);
        w.Put(Host);
        w.Put(Creator);
        w.Put(Arbiter);
        w.Put(GameOwner);
        w.Put(You);
        w.Put((byte)Collision);
        w.Put(TrafficOwners);
        w.Put(IdleKickIn);
        w.Put((byte)Members.Count);
        foreach (var member in Members)
            member.Write(w);
    }

    public static RoomInfo Read(NetDataReader r)
    {
        var room = new RoomInfo
        {
            Version = r.GetUInt(),
            Code = r.GetString(),
            Name = r.GetString(),
            Private = r.GetBool(),
            Max = r.GetByte(),
            Host = r.GetByte(),
            Creator = r.GetByte(),
            Arbiter = r.GetByte(),
            GameOwner = r.GetByte(),
            You = r.GetByte(),
            Collision = (CollisionMode)r.GetByte(),
            TrafficOwners = r.GetBool(),
            IdleKickIn = r.GetShort(),
        };
        for (var n = r.GetByte(); n > 0; n--)
            room.Members.Add(RoomMember.Read(r));
        return room;
    }

    public RoomMember? Member(byte slot)
    {
        foreach (var member in Members)
        {
            if (member.Slot == slot)
                return member;
        }
        return null;
    }
}

public struct VoteInfo
{
    public uint Id;
    public VoteAction Action;
    public byte Target;
    public string TargetName;
    public byte Starter;
    public string Reason;
    public byte Yes;
    public byte No;
    public byte Voters;
    public byte Needed;
    public int EndsInMs;
    public VoteResult Result;
    // -1 = i haven't voted
    public sbyte Mine;
    public bool CanVote;

    public void Write(NetDataWriter w)
    {
        w.Put(Id);
        w.Put((byte)Action);
        w.Put(Target);
        w.Put(TargetName ?? "");
        w.Put(Starter);
        w.Put(Reason ?? "");
        w.Put(Yes);
        w.Put(No);
        w.Put(Voters);
        w.Put(Needed);
        w.Put(EndsInMs);
        w.Put((byte)Result);
        w.Put(Mine);
        w.Put(CanVote);
    }

    public static VoteInfo Read(NetDataReader r) => new()
    {
        Id = r.GetUInt(),
        Action = (VoteAction)r.GetByte(),
        Target = r.GetByte(),
        TargetName = r.GetString(),
        Starter = r.GetByte(),
        Reason = r.GetString(),
        Yes = r.GetByte(),
        No = r.GetByte(),
        Voters = r.GetByte(),
        Needed = r.GetByte(),
        EndsInMs = r.GetInt(),
        Result = (VoteResult)r.GetByte(),
        Mine = r.GetSByte(),
        CanVote = r.GetBool(),
    };
}

public struct ChatEntry
{
    public long Id;
    public byte Slot;
    public string Account;
    public string Name;
    public Staff Staff;
    public string Text;
    public bool System;

    public void Write(NetDataWriter w)
    {
        w.Put(Id);
        w.Put(Slot);
        w.Put(Account ?? "");
        w.Put(Name ?? "");
        w.Put((byte)Staff);
        w.Put(Text);
        w.Put(System);
    }

    public static ChatEntry Read(NetDataReader r) => new()
    {
        Id = r.GetLong(),
        Slot = r.GetByte(),
        Account = r.GetString(),
        Name = r.GetString(),
        Staff = (Staff)r.GetByte(),
        Text = r.GetString(),
        System = r.GetBool(),
    };

    // a joiner gets the room's last lines in one go
    public static List<ChatEntry> ReadAll(NetDataReader r)
    {
        var lines = new List<ChatEntry>();
        while (r.AvailableBytes > 0)
            lines.Add(Read(r));
        return lines;
    }
}

public struct ChatLook
{
    public byte Slot;
    public string Crew;
    public long[] Lines;
    public byte[] Avatar;

    public void Write(NetDataWriter w)
    {
        w.Put(Slot);
        w.Put(Crew);
        w.PutArray(Lines);
        w.Put(Avatar ?? Array.Empty<byte>());
    }

    public static ChatLook Read(NetDataReader r) => new()
    {
        Slot = r.GetByte(),
        Crew = r.GetString(),
        Lines = r.GetLongArray(),
        Avatar = r.GetRemainingBytes(),
    };
}

public struct BlockEntry
{
    public string Account;
    public string Name;
    public byte Flags;

    public static void WriteList(NetDataWriter w, LiveryShow show, IReadOnlyCollection<BlockEntry> blocks)
    {
        w.Put((byte)show);
        w.Put((ushort)blocks.Count);
        foreach (var block in blocks)
        {
            w.Put(block.Account);
            w.Put(block.Name ?? "");
            w.Put(block.Flags);
        }
    }

    public static List<BlockEntry> ReadList(NetDataReader r, out LiveryShow show)
    {
        show = (LiveryShow)r.GetByte();
        var blocks = new List<BlockEntry>();
        for (var n = r.GetUShort(); n > 0; n--)
            blocks.Add(new BlockEntry { Account = r.GetString(), Name = r.GetString(), Flags = r.GetByte() });
        return blocks;
    }
}

public struct FriendEntry
{
    public string Account;
    public string Name;
    public bool Online;
    public string RoomCode;
    public string RoomName;
    public byte Players;
    public byte Max;
    public bool Private;

    public void Write(NetDataWriter w)
    {
        w.Put(Account);
        w.Put(Name ?? "");
        w.Put(Online);
        w.Put(RoomCode ?? "");
        w.Put(RoomName ?? "");
        w.Put(Players);
        w.Put(Max);
        w.Put(Private);
    }

    public static FriendEntry Read(NetDataReader r) => new()
    {
        Account = r.GetString(),
        Name = r.GetString(),
        Online = r.GetBool(),
        RoomCode = r.GetString(),
        RoomName = r.GetString(),
        Players = r.GetByte(),
        Max = r.GetByte(),
        Private = r.GetBool(),
    };
}

public struct NamedAccount
{
    public string Account;
    public string Name;
    // recent players only: 1 = friend, 2 = i asked them, 4 = they asked me
    public byte Bits;

    public const byte FriendBit = 1;
    public const byte AskedBit = 2;
    public const byte AskedMeBit = 4;

    public static void WriteList(NetDataWriter w, IReadOnlyCollection<NamedAccount> accounts)
    {
        w.Put((ushort)accounts.Count);
        foreach (var account in accounts)
        {
            w.Put(account.Account);
            w.Put(account.Name ?? "");
            w.Put(account.Bits);
        }
    }

    public static List<NamedAccount> ReadList(NetDataReader r)
    {
        var accounts = new List<NamedAccount>();
        for (var n = r.GetUShort(); n > 0; n--)
            accounts.Add(new NamedAccount { Account = r.GetString(), Name = r.GetString(), Bits = r.GetByte() });
        return accounts;
    }
}

public sealed class FriendList
{
    public List<FriendEntry> Friends = new();
    public List<NamedAccount> Incoming = new();
    public List<NamedAccount> Outgoing = new();

    public void Write(NetDataWriter w)
    {
        w.Put((ushort)Friends.Count);
        foreach (var friend in Friends)
            friend.Write(w);
        NamedAccount.WriteList(w, Incoming);
        NamedAccount.WriteList(w, Outgoing);
    }

    public static FriendList Read(NetDataReader r)
    {
        var list = new FriendList();
        for (var n = r.GetUShort(); n > 0; n--)
            list.Friends.Add(FriendEntry.Read(r));
        list.Incoming = NamedAccount.ReadList(r);
        list.Outgoing = NamedAccount.ReadList(r);
        return list;
    }
}

public struct InviteEntry
{
    public uint Id;
    public string Account;
    public string Name;
    public string RoomCode;
    public string RoomName;

    public static void WriteList(NetDataWriter w, IReadOnlyCollection<InviteEntry> invites)
    {
        w.Put((byte)invites.Count);
        foreach (var invite in invites)
        {
            w.Put(invite.Id);
            w.Put(invite.Account);
            w.Put(invite.Name ?? "");
            w.Put(invite.RoomCode);
            w.Put(invite.RoomName ?? "");
        }
    }

    public static List<InviteEntry> ReadList(NetDataReader r)
    {
        var invites = new List<InviteEntry>();
        for (var n = r.GetByte(); n > 0; n--)
            invites.Add(new InviteEntry { Id = r.GetUInt(), Account = r.GetString(), Name = r.GetString(), RoomCode = r.GetString(), RoomName = r.GetString() });
        return invites;
    }
}

public struct LiveryNote
{
    public byte[] Hash;
    public LiveryVerdict Verdict;
    public string Reason;
    public long Until;

    public void Write(NetDataWriter w)
    {
        w.Put(Hash);
        w.Put((byte)Verdict);
        w.Put(Reason ?? "");
        w.Put(Until);
    }

    public static LiveryNote Read(NetDataReader r)
    {
        var note = new LiveryNote { Hash = new byte[Protocol.LiveryHashBytes] };
        r.GetBytes(note.Hash, note.Hash.Length);
        note.Verdict = (LiveryVerdict)r.GetByte();
        note.Reason = r.GetString();
        note.Until = r.GetLong();
        return note;
    }
}
