using System;
using System.Collections.Generic;
using System.Numerics;

namespace NightRunnersMP.Shared;

// all the way round or not getting away = circling
public sealed class DriftPath
{
    private const float TurnSeconds = 12f;
    private const float AwaySeconds = 8f;
    private const float StepSeconds = 0.1f;

    private readonly float _maxTurn;
    private readonly float _minAway;
    private readonly List<(float At, Vector2 Spot, float Turned)> _trail = new();
    private float _clock;
    private float _turned;
    private Vector2 _way;

    public DriftPath(float maxTurn, float minAway)
    {
        _maxTurn = maxTurn;
        _minAway = minAway;
    }

    public void Clear()
    {
        _trail.Clear();
        _clock = 0f;
        _turned = 0f;
        _way = Vector2.Zero;
    }

    public bool Circles(float seconds, Vector2 spot, Vector2 velocity)
    {
        _clock += seconds;
        if (velocity.LengthSquared() > 1f)
        {
            if (_way != Vector2.Zero)
                _turned += MathF.Atan2(_way.X * velocity.Y - _way.Y * velocity.X, Vector2.Dot(_way, velocity)) * 180f / MathF.PI;
            _way = velocity;
        }
        if (_trail.Count > 0 && _clock - _trail[^1].At < StepSeconds)
            return false;
        _trail.Add((_clock, spot, _turned));
        _trail.RemoveAll(t => _clock - t.At > TurnSeconds);
        var away = _clock - _trail[0].At < AwaySeconds;
        foreach (var (at, was, turned) in _trail)
        {
            if (MathF.Abs(_turned - turned) > _maxTurn)
                return true;
            away |= _clock - at <= AwaySeconds && Vector2.Distance(was, spot) > _minAway;
        }
        return !away;
    }
}
