using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Logging;
using LiteNetLib.Utils;
using NightRunnersMP.Shared;

namespace NightRunnersMP;

// the races going on in my room and my bets on them. the server decides everything, this only moves the money it says to
internal sealed class Bets
{
    private const int KeptPaid = 200;
    public static readonly int[] Stakes = { 1000, 2500, 5000, 10000, 25000, 50000, 100000 };

    public static bool Enabled = true;
    public static bool WatchEnabled = true;

    private readonly ManualLogSource _log;
    private readonly Action<NetDataWriter> _send;
    private readonly Action<string> _say;
    private readonly Func<byte, string> _nameOf;
    private readonly Func<byte> _me;
    private readonly string _path;
    private readonly NetDataWriter _writer = new();
    private readonly List<long> _paid = new();
    private readonly Queue<BetSlip> _waiting = new();
    private readonly HashSet<ushort> _told = new();
    private float _liveAt;

    public List<LiveRace> Live { get; private set; } = new();

    public Bets(ManualLogSource log, string folder, Action<NetDataWriter> send, Action<string> say, Func<byte, string> nameOf, Func<byte> me)
    {
        _log = log;
        _send = send;
        _say = say;
        _nameOf = nameOf;
        _me = me;
        _path = Path.Combine(folder, "nrmp-bets-paid.txt");
        try
        {
            if (File.Exists(_path))
                _paid.AddRange(File.ReadAllLines(_path).Select(l => long.TryParse(l, out var id) ? id : 0).Where(id => id != 0));
        }
        catch (Exception e)
        {
            _log.LogWarning($"Bets: the list of paid bets didn't load: {e.Message}");
        }
    }

    public static int Wallet => GodConstant.Instance != null ? Counted(GodConstant.Instance) : -1;

    public string Names(LiveRace race) => $"{_nameOf(race.First)} vs {_nameOf(race.Second)}";

    public int OpenLeft(LiveRace race, float now) => race.Open == 0 ? 0 : Math.Max(0, race.Open - (int)(now - _liveAt));

    public LiveRace? RaceOf(byte slot)
    {
        foreach (var race in Live)
            if (race.First == slot || race.Second == slot)
                return race;
        return null;
    }

    public void Clear()
    {
        Live = new List<LiveRace>();
        _told.Clear();
    }

    public void Place(ushort race, byte pick, int amount)
    {
        if (!Enabled)
            return;
        if (Wallet < amount)
        {
            _say("You don't have that much money");
            return;
        }
        _writer.Reset();
        _writer.Put((byte)MsgType.Bet);
        _writer.Put(race);
        _writer.Put(pick);
        _writer.Put(amount);
        _send(_writer);
        _log.LogInfo($"Bets: asked to put {amount:N0} on {_nameOf(pick)} in race {race}");
    }

    public bool Receive(MsgType type, NetDataReader reader, float now)
    {
        switch (type)
        {
            case MsgType.LiveRaces:
                Live = LiveRace.ReadList(reader);
                _liveAt = now;
                _told.RemoveWhere(id => !Live.Exists(r => r.Id == id));
                foreach (var race in Live)
                {
                    if (!_told.Add(race.Id))
                        continue;
                    var mine = race.First == _me() || race.Second == _me();
                    _log.LogInfo($"Bets: race {race.Id}, {Names(race)}, route {race.Route}, bet {race.Wager:N0}, {(race.Open > 0 ? $"bets open for {race.Open} s" : "no bets")}{(mine ? ", my own race" : "")}");
                    if (!mine && (Enabled || WatchEnabled))
                        _say($"{Names(race)} are racing{(race.Wager > 0 ? $" for {race.Wager:N0}" : "")}. {(race.Open > 0 && Enabled ? $"Bets are open for {race.Open} seconds. " : "")}ONLINE > Races to watch");
                }
                return true;
            case MsgType.BetSlip:
                _waiting.Enqueue(BetSlip.Read(reader));
                Tick();
                return true;
            default:
                return false;
        }
    }

    // a slip waits until there's a wallet to put it in
    public void Tick()
    {
        while (_waiting.Count > 0 && GodConstant.Instance != null)
            Take(_waiting.Dequeue());
    }

    private void Take(BetSlip slip)
    {
        var god = GodConstant.Instance;
        var text = SafeText.Clean(slip.Text ?? "", BetRules.MaxNoteLength);
        var before = Counted(god);
        if (slip.Note == BetNote.Taken)
            Move(god, -Math.Min(before, slip.Amount));
        else if (slip.Pay != 0)
        {
            if (!_paid.Contains(slip.Pay))
            {
                Move(god, (int)Math.Min(int.MaxValue - (long)before, slip.Amount));
                Paid(slip.Pay);
            }
            else
                text = null;
            _writer.Reset();
            _writer.Put((byte)MsgType.BetPaid);
            _writer.Put(slip.Pay);
            _send(_writer);
        }
        _log.LogInfo($"Bets: {slip.Note}, {slip.Amount:N0}, payment {slip.Pay}, wallet {before:N0} > {god.player_Money:N0}{(text == null ? ", paid before so not again" : $", \"{text}\"")}");
        if (text == null)
            return;
        _say(slip.Note switch
        {
            BetNote.Taken => $"Bet placed: {text}",
            BetNote.Refused => $"Bet refused: {text}",
            _ => text,
        });
    }

    // player_Money is a copy, the game keeps the real sum in its guarded store and only this call reads it back
    private static int Counted(GodConstant god)
    {
        god.changeMoneyRep(0, 0f, GodConstant.MeetSpots_All.not_assigned, 0f, 0, 0);
        return god.player_Money;
    }

    private void Move(GodConstant god, int amount)
    {
        var before = god.player_Money;
        god.changeMoneyRep(amount, 0f, GodConstant.MeetSpots_All.not_assigned, 0f, 0, 0);
        if (god.player_Money != before + amount)
            _log.LogWarning($"Bets: the wallet went from {before:N0} to {god.player_Money:N0}, not by {amount:N0}");
    }

    private void Paid(long id)
    {
        _paid.Add(id);
        if (_paid.Count > KeptPaid)
            _paid.RemoveRange(0, _paid.Count - KeptPaid);
        try
        {
            File.WriteAllLines(_path, _paid.Select(p => p.ToString()));
        }
        catch (Exception e)
        {
            _log.LogWarning($"Bets: the list of paid bets didn't save: {e.Message}");
        }
    }
}
