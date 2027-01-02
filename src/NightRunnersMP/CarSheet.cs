#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Reflection;
using NightRunnersMP.Shared;
using UnityEngine;

namespace NightRunnersMP;

// only plain number and on/off fields of my car
internal sealed class CarSheet
{
    private const float AnswerSeconds = 0.5f;
    private const int MaxKnown = 512;

    private static readonly Dictionary<string, Type> Kinds = new()
    {
        ["Car"] = typeof(RCC_CarControllerV3), ["Data"] = typeof(CarData), ["Engine"] = typeof(CarEngine), ["Body"] = typeof(Rigidbody), ["Time"] = typeof(Time),
    };

    private readonly Dictionary<string, PropertyInfo> _known = new();
    private (ushort Number, string[] Names)? _ask;
    private float _next;

    public void Asked(ushort number, string[] names) => _ask = (number, names);

    public void Reset() => _ask = null;

    public bool Answer(RCC_CarControllerV3 car, out ushort number, out float[] values)
    {
        number = 0;
        values = null;
        if (_ask is not { } ask || Time.unscaledTime < _next)
            return false;
        _ask = null;
        _next = Time.unscaledTime + AnswerSeconds;
        number = ask.Number;
        values = new float[ask.Names.Length];
        var data = car != null && car.carLocal != null ? car.carLocal.carData : null;
        for (var i = 0; i < values.Length; i++)
            values[i] = car != null ? Value(car, data, ask.Names[i]) : float.NaN;
        return true;
    }

    private float Value(RCC_CarControllerV3 car, CarData data, string name)
    {
        try
        {
            if (Find(name) is not { } field)
                return float.NaN;
            object owner = field.DeclaringType == typeof(Rigidbody) ? car.rigid : field.DeclaringType == typeof(CarData) ? data : field.DeclaringType == typeof(CarEngine) ? data?.carEngine : car;
            return owner == null ? float.NaN : Convert.ToSingle(field.GetValue(field.GetMethod.IsStatic ? null : owner));
        }
        catch (Exception)
        {
            return float.NaN;
        }
    }

    private PropertyInfo Find(string name)
    {
        if (_known.TryGetValue(name, out var found))
            return found;
        var dot = name.IndexOf('.');
        if (dot > 0 && Kinds.TryGetValue(name.Substring(0, dot), out var kind))
        {
            var field = name.Substring(dot + 1);
            const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            found = kind.GetProperty(field, Any);
            var type = found?.PropertyType;
            // fields only, a getter can do more than read
            var plain = kind.Assembly != typeof(CarData).Assembly || kind.GetField("NativeFieldInfoPtr_" + field, Any) != null;
            if (!plain || found?.GetMethod == null || type != typeof(float) && type != typeof(int) && type != typeof(bool))
                found = null;
        }
        if (_known.Count < MaxKnown)
            _known[name] = found;
        return found;
    }
}
#endif
