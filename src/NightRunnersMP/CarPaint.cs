using LiteNetLib.Utils;
using UnityEngine;
#if URP
using PaintType = PlanetJem.Customization.CarPaintType;
using FlakeStyle = PlanetJem.Customization.CarFlakeStyle;
#else
using PaintType = GodConstant.PaintTypeCar;
#endif

namespace NightRunnersMP;

// body, rim, second colour as bytes. server just stores and forwards
internal static class CarPaint
{
    private const int Slots = 4;

    public static byte[] Read(CarLocalCustom car)
    {
        var w = new NetDataWriter();
        Write(w, car.carPaint);
        Write(w, car.rimPaint_front);
        Write(w, car.rimPaint_rear);
        Write(w, car.carPaint_secondColour);
        return w.CopyData();
    }

    public static bool Valid(byte[] paint)
    {
        if (paint == null)
            return false;
        var r = new NetDataReader(paint);
        for (var i = 0; i < Slots; i++)
        {
            if (!r.TryGetBool(out var has))
                return false;
            if (!has)
                continue;
            for (var f = 0; f < 8; f++)
                if (!r.TryGetFloat(out var value) || !float.IsFinite(value))
                    return false;
            if (!r.TryGetInt(out var type) || !System.Enum.IsDefined(typeof(PaintType), (PaintType)type))
                return false;
        }
        return r.EndOfData;
    }

#if URP
    public static byte[] ReadFinish(CarLocalCustom car)
    {
        var w = new NetDataWriter();
        WriteFinish(w, car.carPaint);
        WriteFinish(w, car.rimPaint_front);
        WriteFinish(w, car.rimPaint_rear);
        WriteFinish(w, car.carPaint_secondColour);
        return w.CopyData();
    }

    public static bool ValidFinish(byte[] finish)
    {
        if (finish == null)
            return false;
        var r = new NetDataReader(finish);
        for (var i = 0; i < Slots; i++)
        {
            if (!r.TryGetBool(out var has))
                return false;
            if (!has)
                continue;
            if (!r.TryGetByte(out var type) || !System.Enum.IsDefined(typeof(PaintType), (int)type))
                return false;
            if (!r.TryGetByte(out var flake) || !System.Enum.IsDefined(typeof(FlakeStyle), (int)flake) || !r.TryGetBool(out _))
                return false;
            for (var f = 0; f < 4; f++)
                if (!r.TryGetFloat(out var value) || !float.IsFinite(value))
                    return false;
        }
        return r.EndOfData;
    }
#endif

    // same order as CarApplicator.TryApplyPaint. no material for a paint = leave it unset
    public static void Apply(GodConstant god, CarLocalCustom car, byte[] paint, byte[] finish)
    {
        var r = new NetDataReader(paint);
        var f = finish != null ? new NetDataReader(finish) : null;
        car.carPaint = Assign(god, r, f, car.carPaint_cache, car.carPaint);
        car.rimPaint_front = Assign(god, r, f, car.rimPaint_frontCache, car.rimPaint_front);
        car.rimPaint_rear = Assign(god, r, f, car.rimPaint_rearCache, car.rimPaint_rear);
        car.carPaint_secondColour = Assign(god, r, f, car.carPaint_secondCache, car.carPaint_secondColour);
    }

    private static void Write(NetDataWriter w, car_carOrigin.Car_Paint paint)
    {
        w.Put(paint != null);
        if (paint == null)
            return;
        Write(w, paint.main_colour);
        Write(w, paint.pearl_colour);
        w.Put((int)OnWire(paint.paint_paintType));
    }

    private static void Write(NetDataWriter w, Color c)
    {
        w.Put(c.r);
        w.Put(c.g);
        w.Put(c.b);
        w.Put(c.a);
    }

    private static car_carOrigin.Car_Paint Assign(GodConstant god, NetDataReader r, NetDataReader finish, Material material, car_carOrigin.Car_Paint current)
    {
        var has = r.GetBool();
        var paint = has
            ? new car_carOrigin.Car_Paint
            {
                main_colour = ReadColor(r),
                pearl_colour = ReadColor(r),
                paint_paintType = (PaintType)r.GetInt(),
            }
            : null;
#if URP
        if (has)
            paint.pearl_edge_colour = paint.pearl_colour;
        if (finish != null && finish.GetBool())
        {
            var type = (PaintType)finish.GetByte();
            var flake = (FlakeStyle)finish.GetByte();
            var picked = finish.GetBool();
            var edge = ReadColor(finish);
            // a finish that came for another paint job
            if (has && OnWire(type) == paint.paint_paintType)
            {
                paint.paint_paintType = type;
                paint.flake_style = flake;
                paint.flake_style_picked = picked;
                paint.pearl_edge_colour = edge;
            }
        }
        if (!has)
            return current;
        return material != null ? PlanetJem.Customization.CarPaintCustomizer.ApplyPaint(paint, material) : current;
#else
        if (!has)
            return current;
        return material != null ? god.carPaint_assignValues(paint, material) : current;
#endif
    }

#if URP
    private static void WriteFinish(NetDataWriter w, car_carOrigin.Car_Paint paint)
    {
        w.Put(paint != null);
        if (paint == null)
            return;
        w.Put((byte)paint.paint_paintType);
        w.Put((byte)paint.flake_style);
        w.Put(paint.flake_style_picked);
        Write(w, paint.pearl_edge_colour);
    }

    // 3.2.x only knows 0-8 and drops the whole paint on anything else
    private static PaintType OnWire(PaintType type) => type switch
    {
        PaintType.DullSecondary => PaintType.Matte,
        PaintType.GlossSecondary => PaintType.Gloss,
        PaintType.Candy => PaintType.Pearl,
        PaintType.AnodizedRim => PaintType.MetallicRim,
        _ => type,
    };
#else
    private static PaintType OnWire(PaintType type) => type;
#endif

    private static Color ReadColor(NetDataReader r) => new(r.GetFloat(), r.GetFloat(), r.GetFloat(), r.GetFloat());
}
