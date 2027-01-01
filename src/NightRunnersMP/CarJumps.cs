#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx.Logging;
using HarmonyLib;
using PlanetJem.Multiplayer;
using PlanetJem.Net;
using UnityEngine;

namespace NightRunnersMP;

// log lines for another player's car that leaps. A near car is a real body the game pulls to where its
// driver's last word puts it now, and it is placed there outright once it is SNAP_ERROR (8 m) off
internal sealed class CarJumps
{
    private const float LeapMeters = 1.5f;
    private const float TellEvery = 0.5f;
    private const int TraceFrames = 72;
    private const int TraceAfter = 24;
    private const float TraceEvery = 4f;
    // a near car's body can catch a rail its driver only brushed. the game lets it fall SNAP_ERROR behind and
    // then places it, this slides it back while the gap is still small
    private const float HoldGap = 0.75f;
    private const float HoldSnap = 8f;
    private const float HoldFor = 0.3f;
    private const float HoldRate = 6f;
    private const float HoldStep = 0.6f;

    // the game only nudges a body toward its driver's heading and never resets it, one whose tyres let go swings all the way round.
    // after a knock, a rail counts too, it doesn't steer the body at all for half a second
    private const float TurnFrom = 25f;
    private const float TurnTo = 10f;
    private const float TurnRate = 6f;
    private const float TurnMost = 6f;
    private const double TurnAge = 0.5;

    // a placed car shows a moment ago, a real body shows now. at 150 km/h that is over SNAP_ERROR apart, and past SNAP_ERROR
    // the game jumps from one to the other, back and forth every frame once it is more than the 10 m between its ranges
    private const float GlideRate = 4f;
    private const float GlideMost = 10f;
    private const float GlideDone = 0.6f;
    private const float GlideFar = 20f;
    // inside the 30 m a placed car has to be in, or the glide itself takes it out again
    private const float GlideRange = 29f;
    // NetCar.Update fades handbackOffset_ by this before it places the car
    private const float HandbackRate = 3f;

    public static bool CatchUp = true;
    public static bool Glide = true;
    public static bool KeepHeading = true;
    // NetCar.MAX_PREDICTION and the spacing NetCar.FixedUpdate asks TryGetNewest for
    private const double MaxAhead = 0.3;
    private const double NewestSpan = 0.1;

    private struct Touch
    {
        public string What;
        public bool World;
        public float At;
        public int Worlds;
        public int Placed;
        public float WallAt;
        public float Up;
        public int Points;
    }

    private struct Frame
    {
        public float Time;
        public Vector3 At;
        public float Speed;
        public float WordSpeed;
        public float Gap;
        public float Age;
        public float Delay;
        public bool Body;
        public bool Ahead;
        public bool Stale;
        public bool Placed;
        public bool Slide;
        public float Off;
        public bool Turn;
    }

    private sealed class Track
    {
        public readonly Frame[] Ring = new Frame[TraceFrames];
        public int RingAt;
        public int TraceIn;
        public float Traced = -100f;
        public bool Has;
        public bool Body;
        public Vector3 At;
        public Vector3 Velocity;
        public float Gap;
        public float Told;
        public int Frames;
        public int BodyFrames;
        public int Leaps;
        public float GapSum;
        public float GapWorst;
        public int WorldsAt;
        public int PlacedAt;
        public int Slides;
        public float Slid;
        public bool Sliding;
        public double Word;
        public int Words;
        public double WordGap;
        public float Since;
        public float Uneven;
        public int UnevenFrames;
        public float OffWorst;
        public bool Turning;
        public int Turns;
        public float TurnedFrom;
        public float TurnedAt;
        public bool TurnKnocked;
        public Vector3 Shift;
        public int Glides;
        public int Handbacks;
    }

    private static readonly Dictionary<IntPtr, Touch> Touches = new();
    private static readonly Dictionary<IntPtr, bool> Worlds = new();
    private static ManualLogSource _log;
    private static bool _failed;

    private readonly Track[] _tracks = new Track[Shared.Protocol.MaxRoomPlayers];
    private Vector3 _origin;

    public static void Install(Harmony harmony, ManualLogSource log)
    {
        _log = log;
        harmony.Patch(AccessTools.Method(typeof(NetCar), nameof(NetCar.OnContact)), postfix: new HarmonyMethod(typeof(CarJumps), nameof(Touched)));
        harmony.Patch(AccessTools.Method(typeof(NetCar), nameof(NetCar.ApplyPose)), postfix: new HarmonyMethod(typeof(CarJumps), nameof(Posed)));
    }

    // the track's collider sits on a kinematic body, so no body is not the test for the world
    private static bool IsWorld(Rigidbody body)
    {
        if (body == null)
            return true;
        if (!body.isKinematic)
            return false;
        var key = body.Pointer;
        if (!Worlds.TryGetValue(key, out var world))
            Worlds[key] = world = body.GetComponent<RCC_CarControllerV3>() == null;
        return world;
    }

    private static void Touched(NetCar __instance, Collision collision, bool entered)
    {
        try
        {
            var key = __instance.Pointer;
            Touches.TryGetValue(key, out var touch);
            touch.At = Time.unscaledTime;
            touch.Points = collision.contactCount;
            if (IsWorld(collision.rigidbody) && touch.Points > 0)
            {
                touch.Up = 1f;
                for (var i = 0; i < touch.Points; i++)
                    touch.Up = Mathf.Min(touch.Up, Mathf.Abs(collision.GetContact(i).normal.y));
                if (touch.Up < 0.7f)
                    touch.WallAt = Time.unscaledTime;
            }
            if (entered)
            {
                var body = collision.rigidbody;
                touch.World = IsWorld(body);
                touch.What = body != null ? body.name : collision.collider != null ? collision.collider.name : "something";
                if (touch.World)
                    touch.Worlds++;
            }
            Touches[key] = touch;
        }
        catch (Exception e)
        {
            if (!_failed)
                _log.LogWarning($"Car leap log: could not read a contact: {e.Message}");
            _failed = true;
        }
    }

    private static void Posed(NetCar __instance)
    {
        if (!__instance.IsPhysics)
            return;
        var key = __instance.Pointer;
        Touches.TryGetValue(key, out var touch);
        touch.Placed++;
        Touches[key] = touch;
    }

    public void Clear()
    {
        Array.Clear(_tracks);
        Touches.Clear();
        Worlds.Clear();
    }

    // between the game's pick of the real bodies and it placing the cars
    public void Rank(NetCars cars, ModSession session, byte me, double now, Vector3 origin)
    {
        var seconds = Time.unscaledDeltaTime;
        if (!Glide || seconds <= 0f)
            return;
        foreach (var slot in session.Slots)
        {
            if (slot == me || slot >= cars.netCars_.Length || slot >= _tracks.Length)
                continue;
            var track = _tracks[slot] ??= new Track();
            var held = cars.netCars_[slot];
            if (held == null || held.IsPhysics || held.Car == null || !held.HasState || held.IsParked || held.RaceHidden || held.Interpolator == null || !track.Has)
            {
                track.Shift = Vector3.zero;
                continue;
            }
            var want = Vector3.zero;
            var enters = held.WantsPhysics && cars.physicsAllowed_[slot];
            if (enters && held.Interpolator.TryGetNewest(out var newest, out var previous, NewestSpan) && now - newest.TimeSeconds < TurnAge)
            {
                CarPrediction.Predict(ref newest, ref previous, now, MaxAhead, out var word);
                var gap = NetMeetspots.ToLocal(word.Position, origin) - NetMeetspots.ToLocal(held.shown_.Position, origin);
                var left = (gap - track.Shift).magnitude;
                if (gap.magnitude < GlideFar && left > GlideDone)
                {
                    cars.physicsAllowed_[slot] = false;
                    if (held.PhysicsDistance + left < GlideRange)
                    {
                        if (track.Shift == Vector3.zero)
                            track.Glides++;
                        want = gap;
                    }
                }
                else
                    continue;
            }
            else if (enters)
                continue;
            if (track.Shift == Vector3.zero && want == Vector3.zero)
                continue;
            track.Shift += Vector3.ClampMagnitude((want - track.Shift) * Mathf.Min(1f, GlideRate * seconds), GlideMost * seconds);
            if (want == Vector3.zero && track.Shift.magnitude < 0.02f)
                track.Shift = Vector3.zero;
            held.handbackOffset_ = track.Shift * Mathf.Exp(HandbackRate * seconds);
        }
    }

    private static void HandBack(NetCar held, Track track, float seconds)
    {
        var shift = held.handbackOffset_;
        if (shift == Vector3.zero)
        {
            var car = held.Car.transform;
            shift = track.At + track.Velocity * seconds - car.position;
            if (shift.magnitude > GlideFar)
                return;
            car.position += shift;
            held.handbackOffset_ = shift;
        }
        track.Shift = shift;
        track.Handbacks++;
    }

    public void Tick(NetCars cars, ModSession session, byte me, double now, Vector3 origin, string race)
    {
        var moved = origin != _origin;
        _origin = origin;
        var seconds = Time.unscaledDeltaTime;
        foreach (var slot in session.Slots)
        {
            if (slot == me || slot >= cars.netCars_.Length || slot >= _tracks.Length)
                continue;
            var track = _tracks[slot] ??= new Track();
            var held = cars.netCars_[slot];
            var car = held?.Car;
            if (car == null || !held.HasState || held.IsParked || held.RaceHidden || held.Interpolator == null || !car.gameObject.activeInHierarchy)
            {
                track.Has = false;
                track.Turning = false;
                continue;
            }
            var body = held.IsPhysics && car.rigid != null;
            if (body)
                track.Shift = Vector3.zero;
            else if (Glide && track.Has && track.Body && !moved && seconds > 0f)
                HandBack(held, track, seconds);
            var at = car.transform.position;
            var shown = held.shown_.Velocity;
            var velocity = body ? car.rigid.linearVelocity : new Vector3(shown.X, shown.Y, shown.Z);
            var gap = 0f;
            var age = 0.0;
            var wordSpeed = 0f;
            var slides = false;
            var off = 0f;
            var turns = false;
            if (held.Interpolator.TryGetNewest(out var newest, out var previous, NewestSpan))
            {
                CarPrediction.Predict(ref newest, ref previous, now, MaxAhead, out var word);
                gap = Vector3.Distance(NetMeetspots.ToLocal(word.Position, origin), at);
                age = now - newest.TimeSeconds;
                wordSpeed = newest.Velocity.Length();
                if (newest.TimeSeconds > track.Word)
                {
                    if (track.Word > 0)
                        track.WordGap = Math.Max(track.WordGap, newest.TimeSeconds - track.Word);
                    track.Word = newest.TimeSeconds;
                    track.Words++;
                }
                if (CatchUp && body && gap > HoldGap && gap < HoldSnap && seconds > 0f && Touches.TryGetValue(held.Pointer, out var wall)
                    && wall.WallAt > 0f && Time.unscaledTime - wall.WallAt < HoldFor)
                {
                    var rigid = car.rigid;
                    var step = Vector3.ClampMagnitude((NetMeetspots.ToLocal(word.Position, origin) - rigid.position) * Mathf.Min(1f, HoldRate * seconds), HoldStep);
                    rigid.position += step;
                    rigid.linearVelocity = new Vector3(word.Velocity.X, word.Velocity.Y, word.Velocity.Z);
                    track.Slid += step.magnitude;
                    slides = true;
                }
                var heading = new Quaternion(word.Rotation.X, word.Rotation.Y, word.Rotation.Z, word.Rotation.W);
                off = Quaternion.Angle(car.transform.rotation, heading);
                if (KeepHeading && body && age < TurnAge && off > (track.Turning ? TurnTo : TurnFrom))
                {
                    TurnBack(car.rigid, heading, new Vector3(word.AngularVelocity.X, word.AngularVelocity.Y, word.AngularVelocity.Z));
                    turns = true;
                }
            }
            var placed = Touches.TryGetValue(held.Pointer, out var seen) ? seen.Placed : 0;
            track.Ring[track.RingAt++ % TraceFrames] = new Frame
            {
                Placed = placed != track.PlacedAt, Slide = slides, Off = off, Turn = turns,
                Time = Time.unscaledTime, At = at, Speed = velocity.magnitude, WordSpeed = wordSpeed, Gap = gap, Age = (float)age,
                Delay = (float)held.Interpolator.Delay, Body = body, Ahead = held.Interpolator.IsExtrapolating, Stale = held.Interpolator.IsStale,
            };
            track.PlacedAt = placed;
            track.OffWorst = Mathf.Max(track.OffWorst, off);
            if (turns && !track.Turning)
            {
                track.Turns++;
                track.TurnedFrom = off;
                track.TurnedAt = Time.unscaledTime;
                track.TurnKnocked = held.knockedUntil_ > held.lastStepTime_;
            }
            else if (turns)
                track.TurnedFrom = Mathf.Max(track.TurnedFrom, off);
            else if (track.Turning)
                _log.LogInfo(string.Format(CultureInfo.InvariantCulture, "Game netcode turn: {0:HH:mm:ss.f} slot {1} ({2}) was up to {3:0} degrees off its driver's heading at {4:0} km/h, turned back over {5:0.00} s to {6:0} degrees, {7}, {8}, last touched {9} {10:0.0} s before, {11}",
                    DateTime.Now, slot, session.NameOf(slot), track.TurnedFrom, velocity.magnitude * 3.6f, Time.unscaledTime - track.TurnedAt, off, body ? "real body" : "placed car", race,
                    Touches.TryGetValue(held.Pointer, out var hit) && hit.What != null ? hit.What : "nothing", track.TurnedAt - hit.At, track.TurnKnocked ? "knocked loose" : "not knocked"));
            track.Turning = turns;
            if (slides && !track.Sliding)
                track.Slides++;
            track.Sliding = slides;
            if (track.TraceIn > 0 && --track.TraceIn == 0)
                Trace(slot, session.NameOf(slot), track);
            if (track.Has && !moved && seconds > 0f)
            {
                var leap = at - track.At - track.Velocity * seconds;
                if (track.Velocity.magnitude > 5f)
                {
                    track.Uneven += leap.magnitude / (track.Velocity.magnitude * seconds);
                    track.UnevenFrames++;
                }
                if (leap.magnitude > LeapMeters)
                {
                    track.Leaps++;
                    if (Time.unscaledTime - track.Told >= TellEvery)
                    {
                        track.Told = Time.unscaledTime;
                        Tell(slot, session.NameOf(slot), held, leap, seconds, track, body, age, race);
                        if (track.TraceIn == 0 && Time.unscaledTime - track.Traced >= TraceEvery)
                        {
                            track.Traced = Time.unscaledTime;
                            track.TraceIn = TraceAfter;
                        }
                    }
                }
            }
            track.Has = true;
            track.Body = body;
            track.At = at;
            track.Velocity = velocity;
            track.Gap = gap;
            track.Frames++;
            track.GapSum += gap;
            track.GapWorst = Mathf.Max(track.GapWorst, gap);
            if (body)
                track.BodyFrames++;
        }
    }

    private static void TurnBack(Rigidbody rigid, Quaternion heading, Vector3 spin)
    {
        (heading * Quaternion.Inverse(rigid.rotation)).ToAngleAxis(out var angle, out var axis);
        if (angle > 180f)
            angle -= 360f;
        rigid.angularVelocity = spin + axis * Mathf.Clamp(angle * Mathf.Deg2Rad * TurnRate, -TurnMost, TurnMost);
    }

    private static string Way(Vector3 leap, Vector3 velocity)
    {
        var up = Mathf.Abs(leap.y);
        var flat = new Vector3(leap.x, 0f, leap.z);
        if (up > flat.magnitude)
            return leap.y > 0f ? "up" : "down";
        var heading = new Vector3(velocity.x, 0f, velocity.z);
        if (heading.magnitude < 1f)
            return "aside";
        var along = Vector3.Dot(flat, heading.normalized);
        return Mathf.Abs(along) < flat.magnitude * 0.7f ? "sideways" : along > 0f ? "ahead" : "back";
    }

    private void Tell(byte slot, string name, NetCar held, Vector3 leap, float seconds, Track track, bool body, double age, string race)
    {
        var touched = "touched nothing yet";
        if (Touches.TryGetValue(held.Pointer, out var touch) && touch.What != null)
            touched = string.Format(CultureInfo.InvariantCulture, "last touched {0}{1} {2:0.0} s before ({3} points, flattest {4:0.00})", touch.What, touch.World ? " (the world)" : "", Time.unscaledTime - touch.At, touch.Points, touch.Up);
        _log.LogInfo(string.Format(CultureInfo.InvariantCulture,
            "Game netcode leap: {0:HH:mm:ss.f} slot {1} ({2}) moved {3:0.0} m {4} in one frame of {5:0} ms at {6:0} km/h, {7}{8}, before that {9:0.0} m from where its driver's last word puts it, that word {10:0} ms old, {11}, {12}, {13}",
            DateTime.Now, slot, name, leap.magnitude, Way(leap, track.Velocity), seconds * 1000f, track.Velocity.magnitude * 3.6f,
            body ? "real body" : "placed car", body != track.Body ? ", switched this frame" : "", track.Gap, age * 1000.0, touched,
            held.Ghosted ? "no contact with me" : "contact with me on", race));
    }

    private static void Trace(byte slot, string name, Track track)
    {
        var count = Math.Min(track.RingAt, TraceFrames);
        var first = track.Ring[(track.RingAt - count) % TraceFrames];
        var text = new System.Text.StringBuilder();
        var along = 0f;
        var last = first;
        for (var i = 0; i < count; i++)
        {
            var frame = track.Ring[(track.RingAt - count + i) % TraceFrames];
            along += Vector3.Distance(frame.At, last.At);
            last = frame;
            text.AppendFormat(CultureInfo.InvariantCulture, " | {0:0} {1}{2}{3}{10} {4:0.0}m {5:0}/{6:0}kmh gap{7:0.0} age{8:0} delay{9:0} off{11:0}{12}",
                (frame.Time - first.Time) * 1000f, frame.Body ? frame.Slide ? "H" : "B" : "P", frame.Ahead ? "x" : "", frame.Stale ? "s" : "", along,
                frame.Speed * 3.6f, frame.WordSpeed * 3.6f, frame.Gap, frame.Age * 1000f, frame.Delay * 1000f, frame.Placed ? "!" : "", frame.Off, frame.Turn ? "T" : "");
        }
        _log.LogInfo($"Game netcode leap trace: slot {slot} ({name}), per frame: ms, B real body, H real body being slid back off a rail, or P placed car (x ahead of its last word, s stale, ! body placed outright), metres travelled, shown speed/speed in its driver's last word, gap, age of that word, playback delay, degrees off its driver's heading (T being turned back){text}");
    }

    public string Health(ModSession session, NetCars cars)
    {
        var text = "";
        foreach (var slot in session.Slots)
        {
            var track = slot < _tracks.Length ? _tracks[slot] : null;
            if (track == null || track.Frames == 0)
                continue;
            var held = slot < cars.netCars_.Length ? cars.netCars_[slot] : null;
            var worlds = held != null && Touches.TryGetValue(held.Pointer, out var touch) ? touch.Worlds : track.WorldsAt;
            text += string.Format(CultureInfo.InvariantCulture, "{0}{1}: real body {2:0}% of the time, {3:0.0} m on average from where its driver's last word puts it, worst {4:0.0} m, {5} leaps, {6} touches of the world, slid back {7} times over {8:0.0} m after a rail held it",
                text.Length > 0 ? "; " : "", session.NameOf(slot), 100f * track.BodyFrames / track.Frames, track.GapSum / track.Frames, track.GapWorst, track.Leaps, worlds - track.WorldsAt, track.Slides, track.Slid);
            var spent = Mathf.Max(0.1f, Time.unscaledTime - track.Since);
            text += string.Format(CultureInfo.InvariantCulture, ", {0:0} states/s, longest gap {1:0} ms, {2:0}% off its speed per frame", track.Words / spent, track.WordGap * 1000.0, track.UnevenFrames > 0 ? 100f * track.Uneven / track.UnevenFrames : 0f);
            text += string.Format(CultureInfo.InvariantCulture, ", worst {0:0} degrees off its driver's heading, turned back {1} times", track.OffWorst, track.Turns);
            text += string.Format(CultureInfo.InvariantCulture, ", glided {0} times to a real body and {1} times back", track.Glides, track.Handbacks);
            track.Glides = track.Handbacks = 0;
            track.OffWorst = 0f;
            track.Turns = 0;
            track.Since = Time.unscaledTime;
            track.Words = track.UnevenFrames = 0;
            track.WordGap = 0;
            track.Uneven = 0f;
            track.Frames = track.BodyFrames = track.Leaps = track.Slides = 0;
            track.GapSum = track.GapWorst = track.Slid = 0f;
            track.WorldsAt = worlds;
        }
        return $"my game {(Application.isFocused ? "in front" : "in the background")}, {(text.Length > 0 ? text : "nobody's car drawn")}";
    }
}
#endif
