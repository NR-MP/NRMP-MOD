#if GAME_ONLINE
using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.Attributes;
using Il2CppInterop.Runtime.Injection;
using PlanetJem.Net;

namespace NightRunnersMP;

// the game's ISession, answered by the mod: its car code talks to this and the bytes ride the NRMP relay
internal sealed class ModSession : Il2CppSystem.Object
{
    private static bool _registered;

    private readonly Dictionary<byte, SessionMember> _bySlot = new();
    private Il2CppSystem.Collections.Generic.List<SessionMember> _list;
    private Il2CppSystem.Collections.Generic.IReadOnlyList<SessionMember> _shown;
    private readonly Dictionary<byte, SessionMember> _others = new();
    private Il2CppSystem.Collections.Generic.List<SessionMember> _room;
    private Il2CppSystem.Collections.Generic.IReadOnlyList<SessionMember> _roomShown;
    private Action<byte, byte, IntPtr, int> _send;
    private byte _me = byte.MaxValue;
    private byte _owner = byte.MaxValue;

    // the ONLINE page lists the whole room. the game's netcode only ever sees the players it can talk to
    public static bool ForPage;

    public ModSession(IntPtr pointer) : base(pointer) { }

    public ModSession() : base(ClassInjector.DerivedConstructorPointer<ModSession>()) => ClassInjector.DerivedConstructorBody(this);

    [HideFromIl2Cpp]
    public static ModSession Create(Action<byte, byte, IntPtr, int> send)
    {
        if (!_registered)
        {
            ClassInjector.RegisterTypeInIl2Cpp<ModSession>(new RegisterTypeOptions { Interfaces = new Il2CppInterfaceCollection(new[] { typeof(ISession), typeof(Il2CppSystem.IDisposable) }) });
            _registered = true;
        }
        var session = new ModSession { _send = send };
        session._list = new Il2CppSystem.Collections.Generic.List<SessionMember>();
        session._shown = session._list.Cast<Il2CppSystem.Collections.Generic.IReadOnlyList<SessionMember>>();
        session._room = new Il2CppSystem.Collections.Generic.List<SessionMember>();
        session._roomShown = session._room.Cast<Il2CppSystem.Collections.Generic.IReadOnlyList<SessionMember>>();
        return session;
    }

    [HideFromIl2Cpp]
    public void SetSlots(byte me, byte owner)
    {
        _me = me;
        _owner = owner;
    }

    [HideFromIl2Cpp]
    public bool Has(byte slot) => _bySlot.ContainsKey(slot);

    [HideFromIl2Cpp]
    public IEnumerable<byte> Slots => _bySlot.Keys;

    [HideFromIl2Cpp]
    public string NameOf(byte slot) => _bySlot.TryGetValue(slot, out var member) ? member.Name : "?";

    // a player's id in the game's eyes. not the account: guests behind one address share theirs
    [HideFromIl2Cpp]
    public static string IdOf(byte slot) => "p" + slot;

    [HideFromIl2Cpp]
    public static bool SlotOf(string id, out byte slot)
    {
        slot = 0;
        return id is { Length: > 1 } && id[0] == 'p' && byte.TryParse(id.AsSpan(1), out slot);
    }

    [HideFromIl2Cpp]
    public SessionMember Add(byte slot, string name, bool newcomer)
    {
        var member = new SessionMember(new PlayerSlot(slot), IdOf(slot), name ?? "") { IsNewcomer = newcomer };
        _bySlot[slot] = member;
        _list.Add(member);
        return member;
    }

    [HideFromIl2Cpp]
    public void SetRoom(IEnumerable<(byte Slot, string Name)> everyone)
    {
        _room.Clear();
        _others.Clear();
        foreach (var (slot, name) in everyone)
        {
            if (!_bySlot.TryGetValue(slot, out var member))
                _others[slot] = member = new SessionMember(new PlayerSlot(slot), IdOf(slot), name ?? "");
            _room.Add(member);
        }
    }

    [HideFromIl2Cpp]
    public SessionMember Remove(byte slot)
    {
        if (!_bySlot.Remove(slot, out var member))
            return null;
        _list.Remove(member);
        return member;
    }

    public bool IsJoined => true;
    public bool IsOwner => _me == _owner;
    public NetRole LocalRole => _me == _owner ? NetRole.Host : NetRole.Peer;
    public PlayerSlot LocalSlot => new(_me);
    public PlayerSlot OwnerSlot => new(_owner);
    public Il2CppSystem.Collections.Generic.IReadOnlyList<SessionMember> Members => ForPage ? _roomShown : _shown;
    public SessionMember GetMember(PlayerSlot slot) => _bySlot.TryGetValue(slot.Value, out var member) || ForPage && _others.TryGetValue(slot.Value, out member) ? member : null;
    public void Leave() { }
    public void Poll(ISessionListener listener) { }

    public void SendTo(PlayerSlot slot, Il2CppSystem.ReadOnlySpan<byte> data, NetChannel channel)
    {
        var to = slot.Value;
        if (to != _me && _bySlot.ContainsKey(to))
            Ship(to, data, channel);
    }

    public void SendToAll(Il2CppSystem.ReadOnlySpan<byte> data, NetChannel channel) => Ship(byte.MaxValue, data, channel);

    public bool TryGetStats(PlayerSlot slot, out PeerStats stats)
    {
        var rtt = GamePage.RttTo(slot.Value);
        stats = new PeerStats { RttMs = Math.Max(rtt, 0), Relayed = true };
        return rtt >= 0;
    }

    public void Dispose() { }

    [HideFromIl2Cpp]
    private unsafe void Ship(byte to, Il2CppSystem.ReadOnlySpan<byte> data, NetChannel channel)
    {
        var length = data.Length;
        if (length <= 0)
            return;
        // a boxed span: object header, then where the bytes are, then how many
        var bytes = *(IntPtr*)(data.Pointer + 2 * IntPtr.Size);
        _send(to, (byte)channel, bytes, length);
    }
}
#endif
