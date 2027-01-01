#if GAME_ONLINE
using System.Globalization;
using BepInEx.Configuration;
using PlanetJem.Races;
using PlanetJem.UI.Pause;
using UnityEngine;

namespace NightRunnersMP;

internal sealed class DriftScore
{
    private const float MinKmh = 30f;
    private const float FullKmh = 110f;
    private const float MinAngle = 12f;
    private const float FullAngle = 50f;
    private const float SpunAngle = 120f;
    private const float PointsPerSecond = 600f;
    private const float MaxMultiplier = 5f;
    private const float SecondsPerStep = 3f;
    private const float LinkSeconds = 1.3f;
    private const float CrashKick = 3f;
    private const float BurnoutKmh = 15f;
    private const float BurnoutSpin = 35f;
    private const float BurnoutPerSecond = 120f;
    private const float DonutKmh = 45f;
    private const float DonutPoints = 500f;
    private const float KickPoints = 150f;
    private const float KickGap = 1.5f;
    private const float MinShown = 100f;
    private const float ResultSeconds = 2.5f;
    private const float NoteSeconds = 1.2f;
    private const float DesignHeight = 1080f;
    private const float Top = 150f;

    public static bool On;

    private static ConfigEntry<int> _best;
    private RCC_CarControllerV3 _car;
    private float _points;
    private float _held;
    private float _angle;
    private float _idle;
    private float _turned;
    private float _yaw;
    private float _kickAt;
    private bool _kicked;
    private bool _crashed;
    private Vector3 _velocity;
    private bool _moving;
    private string _result;
    private bool _lost;
    private float _resultUntil;
    private string _note;
    private float _noteUntil;
    private GUIStyle _style;

    public static void Install(ConfigFile config)
    {
        _best = config.Bind("Drift", "Best", 0, "Your best drift so far.");
    }

    private float Multiplier => Mathf.Min(MaxMultiplier, 1f + _held / SecondsPerStep);

    private int Total => Mathf.RoundToInt(_points * Multiplier);

    public void FixedTick(RCC_CarControllerV3 car)
    {
        var body = car != null ? car.rigid : null;
        if (body == null)
        {
            _moving = false;
            return;
        }
        var velocity = body.velocity;
        if (_moving && _points > 0f && (velocity - _velocity).sqrMagnitude > CrashKick * CrashKick)
            _crashed = true;
        _velocity = velocity;
        _moving = true;
    }

    public void Tick(RCC_CarControllerV3 car, bool busy)
    {
        var god = GodConstant.Instance;
        if (!On || busy || car == null || god == null || car != _car || !car.canControl
            || god.scene_currentType != GodConstant.Scene_currentType.FREEROAM || PauseMenuItem.ResolveMode(god) != PauseMenuMode.Freeroam)
        {
            _car = car;
            Reset();
            _result = null;
            _note = null;
            return;
        }
        var step = Time.deltaTime;
        if (step <= 0f)
            return;
        if (_crashed)
        {
            var lost = Total;
            Reset();
            if (lost >= MinShown)
                Result("DRIFT LOST", true);
            return;
        }

        var forward = Vector3.ProjectOnPlane(car.transform.forward, Vector3.up);
        var going = Vector3.ProjectOnPlane(_velocity, Vector3.up);
        var kmh = going.magnitude * 3.6f;
        var yaw = car.transform.eulerAngles.y;
        var turn = Mathf.DeltaAngle(_yaw, yaw);
        _yaw = yaw;
        _angle = kmh > 1f ? Vector3.Angle(forward, going) : 0f;
        var ground = RaceCarPhysics.IsOnGround(car);
        var drifting = ground && kmh >= MinKmh && _angle >= MinAngle && _angle <= SpunAngle && car.carData != null && car.carData.IsSidewaysDrifting();
        var burning = !drifting && ground && kmh < BurnoutKmh && Spin(car) - kmh > BurnoutSpin;
        if (drifting)
        {
            _held += step;
            _points += PointsPerSecond * step * Mathf.Clamp01(kmh / FullKmh) * Mathf.Clamp01(_angle / FullAngle);
            Kick(car.carData);
            Donut(kmh, turn);
        }
        else if (burning)
            _points += BurnoutPerSecond * step;
        if (drifting || burning)
        {
            _idle = 0f;
            return;
        }
        _turned = 0f;
        if (_points <= 0f)
            return;
        _idle += step;
        if (_idle >= LinkSeconds)
            Bank();
    }

    private static float Spin(RCC_CarControllerV3 car)
    {
        var most = 0f;
        foreach (var wheel in new[] { car.FrontLeftWheelCollider, car.FrontRightWheelCollider, car.RearLeftWheelCollider, car.RearRightWheelCollider })
            if (wheel != null)
                most = Mathf.Max(most, Mathf.Abs(wheel.wheelRPMToSpeed));
        return most;
    }

    private void Kick(CarData data)
    {
        var kick = data.clutchKick;
        if (kick && !_kicked && Time.time >= _kickAt)
        {
            _kickAt = Time.time + KickGap;
            _points += KickPoints;
            Note("CLUTCH KICK");
        }
        _kicked = kick;
    }

    private void Donut(float kmh, float turn)
    {
        if (kmh > DonutKmh || turn * _turned < 0f)
            _turned = 0f;
        else
            _turned += turn;
        if (Mathf.Abs(_turned) < 360f)
            return;
        _turned = 0f;
        _points += DonutPoints;
        Note("DONUT");
    }

    private void Bank()
    {
        var total = Total;
        Reset();
        if (total < MinShown)
            return;
        var best = total > _best.Value;
        if (best)
            _best.Value = total;
        Result(best ? $"{Number(total)}  NEW BEST" : Number(total), false);
    }

    private void Reset()
    {
        _points = 0f;
        _held = 0f;
        _idle = 0f;
        _turned = 0f;
        _crashed = false;
    }

    private void Result(string text, bool lost)
    {
        _result = text;
        _lost = lost;
        _resultUntil = Time.time + ResultSeconds;
    }

    private void Note(string text)
    {
        _note = text;
        _noteUntil = Time.time + NoteSeconds;
    }

    private static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture);

    public void Draw()
    {
        var live = Total >= MinShown;
        if (!live && (_result == null || Time.time >= _resultUntil))
            return;
        if (_style == null || _style.font != Avatars.TagFont)
            _style = new GUIStyle(GUI.skin.label) { font = Avatars.TagFont, alignment = TextAnchor.MiddleCenter, richText = false, wordWrap = false };
        var scale = Screen.height / DesignHeight;
        if (!live)
        {
            Line(_result, 0f, 40, scale, _lost ? new Color(1f, 0.35f, 0.3f) : Color.white);
            return;
        }
        Line(Number(Total), 0f, 44, scale, Color.white);
        Line($"x{Multiplier.ToString("0.0", CultureInfo.InvariantCulture)}   {Mathf.RoundToInt(_angle)}°   BEST {Number(_best.Value)}", 46f, 18, scale, new Color(1f, 1f, 1f, 0.8f));
        if (_note != null && Time.time < _noteUntil)
            Line(_note, 72f, 20, scale, new Color(1f, 0.8f, 0.3f));
    }

    private void Line(string text, float down, int size, float scale, Color colour)
    {
        _style.fontSize = Mathf.RoundToInt(size * scale);
        var rect = new Rect(0f, (Top + down) * scale, Screen.width, (size + 12) * scale);
        _style.normal.textColor = new Color(0f, 0f, 0f, colour.a);
        GUI.Label(new Rect(rect.x + 2f * scale, rect.y + 2f * scale, rect.width, rect.height), text, _style);
        _style.normal.textColor = colour;
        GUI.Label(rect, text, _style);
    }

    public string Test() => $"points {_points:0}, held {_held:0.0}, angle {_angle:0}, x{Multiplier:0.0}, idle {_idle:0.0}, best {_best.Value}, last {_result}";
}
#endif
