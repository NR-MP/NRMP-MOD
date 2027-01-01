#if GAME_ONLINE
using PlanetJem.Net;
using Num = System.Numerics;

namespace NightRunnersMP;

// other players' cars run through the game's own interpolator, so they move the way its online mode moves them
internal sealed class GameSmoother
{
    private const float MaxSpinGapSeconds = 0.25f;

    private readonly CarInterpolator _interpolator;
    private readonly bool _spins;
    private const double DriftPerMs = 0.001;

    private ushort _sequence;
    private double _offsetMs;
    private double _offsetAtMs;
    private bool _hasLast;
    private uint _lastMs;
    private Num.Quaternion _lastRotation;

    public GameSmoother(CarInterpolator interpolator = null, bool spins = true)
    {
        _interpolator = interpolator ?? new CarInterpolator();
        _spins = spins;
    }

    public void Push(in Shared.CarState state, double nowSeconds)
    {
        if (_hasLast && state.TimeMs <= _lastMs)
            return;
        var spin = state.AngularVelocity;
        // mods from before protocol 7 send no spin, the game's interpolator turns the car with it
        if (_spins && spin == default && _hasLast)
        {
            var seconds = (state.TimeMs - _lastMs) / 1000f;
            var turn = Num.Quaternion.Normalize(state.Rotation * Num.Quaternion.Conjugate(_lastRotation));
            if (turn.W < 0f)
                turn = Num.Quaternion.Negate(turn);
            var axis = new Num.Vector3(turn.X, turn.Y, turn.Z);
            var sine = axis.Length();
            if (seconds < MaxSpinGapSeconds && sine > 1e-5f)
                spin = axis / sine * (2f * System.MathF.Atan2(sine, turn.W) / seconds);
        }
        // the game's interpolator wants sender times on my clock, its own mode shares one session clock.
        // the quickest delivery seen is taken as no delay at all, let go slowly so two clocks may drift
        var nowMs = nowSeconds * 1000.0;
        var transit = nowMs - state.TimeMs;
        _offsetMs = _hasLast ? System.Math.Min(_offsetMs + (nowMs - _offsetAtMs) * DriftPerMs, transit) : transit;
        _offsetAtMs = nowMs;
        _hasLast = true;
        _lastMs = state.TimeMs;
        _lastRotation = state.Rotation;
        var mine = new CarState
        {
            Time = (uint)System.Math.Max(0.0, state.TimeMs + _offsetMs),
            // theirs is 0 from older mods, and the game drops what doesn't count up
            Sequence = ++_sequence,
            Scene = (byte)state.Scene,
            Position = new Vector3d(state.Position.X, state.Position.Y, state.Position.Z),
            Rotation = new Il2CppSystem.Numerics.Quaternion(state.Rotation.X, state.Rotation.Y, state.Rotation.Z, state.Rotation.W),
            Velocity = new Il2CppSystem.Numerics.Vector3(state.Velocity.X, state.Velocity.Y, state.Velocity.Z),
            AngularVelocity = new Il2CppSystem.Numerics.Vector3(spin.X, spin.Y, spin.Z),
            Rpm = state.Rpm,
            Gas = state.Gas / 255f,
            Brake = state.Brake / 255f,
        };
        _interpolator.Add(ref mine, nowSeconds);
    }

    public bool TrySample(double nowSeconds, out Num.Vector3 position, out Num.Quaternion rotation)
    {
        position = default;
        rotation = Num.Quaternion.Identity;
        if (!_interpolator.Sample(nowSeconds, out var state))
            return false;
        var at = state.Position;
        position = new Num.Vector3((float)at.X, (float)at.Y, (float)at.Z);
        var turn = state.Rotation;
        rotation = new Num.Quaternion(turn.X, turn.Y, turn.Z, turn.W);
        return true;
    }

    // NRMP_TEST_SMOOTH=1: a car on a circle through the game's interpolator, to see what comes out without driving
    public static void SelfTest(BepInEx.Logging.ManualLogSource log)
    {
        if (System.Environment.GetEnvironmentVariable("NRMP_TEST_SMOOTH") != "1")
            return;
        var probe = new CarState { Time = 1000 };
        log.LogInfo($"Smooth test: Time 1000 is {probe.TimeSeconds} s");
        foreach (var (label, sendMs, frameMs, lateMs, withSpin) in new[] { ("bot", 33.4, 4.0, 8.0, false), ("bot with spin", 33.4, 4.0, 8.0, true), ("even 60 fps", 33.4, 16.6, 0.0, true), ("even 250 fps", 33.4, 4.0, 0.0, true) })
        {
            var smoother = new GameSmoother();
            var random = new System.Random(1);
            const float radius = 15f, speed = 0.4f;
            var nextSend = 0.0;
            var pending = new System.Collections.Generic.Queue<(double At, Shared.CarState State)>();
            Num.Vector3 last = default;
            var hasLast = false;
            double least = double.MaxValue, most = 0, sum = 0, worstRadius = 0, worstTurn = 0;
            int samples = 0, missed = 0, extrapolated = 0, stale = 0;
            var lastYaw = 0.0;
            for (var now = 5000.0; now < 13000.0; now += frameMs)
            {
                while (nextSend <= now - 5000.0)
                {
                    var t = (float)(nextSend / 1000.0);
                    var angle = t * speed;
                    var velocity = new Num.Vector3(-System.MathF.Sin(angle), 0, System.MathF.Cos(angle)) * radius * speed;
                    pending.Enqueue((nextSend + 5000.0 + 40.0 + random.NextDouble() * lateMs, new Shared.CarState
                    {
                        TimeMs = (uint)nextSend,
                        Position = new Num.Vector3(System.MathF.Cos(angle), 0, System.MathF.Sin(angle)) * radius,
                        Rotation = Num.Quaternion.CreateFromAxisAngle(Num.Vector3.UnitY, System.MathF.Atan2(velocity.X, velocity.Z)),
                        Velocity = velocity,
                        AngularVelocity = withSpin ? new Num.Vector3(0, -speed, 0) : default,
                    }));
                    nextSend += sendMs;
                }
                while (pending.Count > 0 && pending.Peek().At <= now)
                    smoother.Push(pending.Dequeue().State, System.Math.Floor(now) / 1000.0);
                if (!smoother.TrySample(now / 1000.0, out var position, out var rotation))
                {
                    missed++;
                    continue;
                }
                if (smoother._interpolator.IsExtrapolating)
                    extrapolated++;
                if (smoother._interpolator.IsStale)
                    stale++;
                var yaw = System.Math.Atan2(2 * (rotation.W * rotation.Y + rotation.X * rotation.Z), 1 - 2 * (rotation.Y * rotation.Y + rotation.X * rotation.X));
                if (hasLast && now > 7000.0)
                {
                    var step = (position - last).Length() / (frameMs / 1000.0);
                    least = System.Math.Min(least, step);
                    most = System.Math.Max(most, step);
                    sum += step;
                    samples++;
                    worstRadius = System.Math.Max(worstRadius, System.Math.Abs(position.Length() - radius));
                    var turned = yaw - lastYaw;
                    if (turned > System.Math.PI) turned -= 2 * System.Math.PI;
                    if (turned < -System.Math.PI) turned += 2 * System.Math.PI;
                    worstTurn = System.Math.Max(worstTurn, System.Math.Abs(turned / (frameMs / 1000.0) + speed));
                }
                last = position;
                lastYaw = yaw;
                hasLast = true;
            }
            log.LogInfo($"Smooth test {label}: speed should be {radius * speed:0.00}, was {least:0.00} to {most:0.00}, mean {sum / System.Math.Max(1, samples):0.00}; off the circle up to {worstRadius * 100:0.0} cm; turn rate off by up to {worstTurn:0.000} rad/s; "
                + $"{missed} frames without a pose, {extrapolated} extrapolated, {stale} stale; delay {smoother._interpolator.Delay * 1000:0} ms, target {smoother._interpolator.TargetDelay * 1000:0} ms");
        }
    }

    public void Clear()
    {
        _interpolator.Clear();
        _hasLast = false;
    }
}
#endif
