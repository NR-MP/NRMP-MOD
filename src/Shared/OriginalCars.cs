using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using LiteNetLib.Utils;

namespace NightRunnersMP.Shared;

public enum ModPart : byte
{
    Car,
    Front,
    Engine,
}

public enum ModsKind : byte
{
    Mine,
    Seen,
}

// one thing on a car the game didn't ship with
public struct ModPiece
{
    public const int Size = 13;
    public const int Max = 3;

    public ModPart Part;
    public ushort Model;
    public byte Chassis;
    // the front end's chassis or the engine type
    public byte Value;
    public ulong Id;

    public void Write(NetDataWriter writer)
    {
        writer.Put((byte)Part);
        writer.Put(Model);
        writer.Put(Chassis);
        writer.Put(Value);
        writer.Put(Id);
    }

    public static bool TryReadAll(NetDataReader reader, out ModPiece[] pieces)
    {
        pieces = Array.Empty<ModPiece>();
        if (!reader.TryGetByte(out var count) || count > Max || reader.AvailableBytes < count * Size)
            return false;
        pieces = new ModPiece[count];
        for (var i = 0; i < count; i++)
        {
            pieces[i] = new ModPiece { Part = (ModPart)reader.GetByte(), Model = reader.GetUShort(), Chassis = reader.GetByte(), Value = reader.GetByte(), Id = reader.GetULong() };
            if (pieces[i].Part > ModPart.Engine)
                return false;
        }
        return true;
    }

    public static void WriteAll(NetDataWriter writer, ModPiece[] pieces)
    {
        writer.Put((byte)pieces.Length);
        foreach (var piece in pieces)
            piece.Write(writer);
    }

    // 0 = nothing on it
    public static ulong Key(ModPiece[] pieces)
    {
        if (pieces.Length == 0)
            return 0;
        var text = new StringBuilder();
        foreach (var p in pieces)
            text.Append(p.Part).Append(p.Model).Append('.').Append(p.Chassis).Append('.').Append(p.Value).Append('.').Append(p.Id).Append(' ');
        return OriginalCars.Hash(text.ToString());
    }
}

// the front of the game's own CarSpawn message
public struct SpawnCar
{
    public const byte Type = 19;
    private const int FlagsAt = 1;
    private const int ChassisAt = 2;
    private const int FrontAt = 3;
    private const int EngineAt = 18;
    private const byte HasFront = 2;

    public string Name;
    public byte Chassis;
    public byte Front;
    public byte Engine;

    public static bool TryRead(byte[] data, int offset, int length, out SpawnCar car)
    {
        car = default;
        if (length < 5 || offset < 0 || offset + length > data.Length || data[offset] != Type)
            return false;
        var name = data[offset + 2];
        var build = offset + BuildAt(data, offset);
        if (length < 5 + name + EngineAt + 1 || BitConverter.ToUInt16(data, build - 2) != length - 5 - name)
            return false;
        car.Name = Encoding.UTF8.GetString(data, offset + 3, name);
        car.Chassis = data[build + ChassisAt];
        car.Front = (data[build + FlagsAt] & HasFront) != 0 ? data[build + FrontAt] : car.Chassis;
        car.Engine = data[build + EngineAt];
        return true;
    }

    public static int BuildAt(byte[] data, int offset) => 5 + data[offset + 2];

    public bool Original => OriginalCars.Model(Name) is var model && OriginalCars.Has(ModPart.Car, model, Chassis, 0) && OriginalCars.Has(ModPart.Front, model, Chassis, Front)
        && OriginalCars.Has(ModPart.Engine, model, Chassis, Engine);
}

// every car, front end and engine in the 3.4.7 catalog, unfinished ones too. made by table.py, has to be made again for a game update that adds cars
public static class OriginalCars
{
    private sealed class Row
    {
        public readonly HashSet<ulong> Cars = new();
        public readonly HashSet<(byte Front, ulong Id)> Fronts = new();
        public readonly HashSet<(byte Engine, ulong Id)> Engines = new();
    }

    private static readonly Dictionary<string, int> Models = new();
    private static readonly HashSet<int> Ids = new();
    private static readonly Dictionary<(int Model, int Chassis), Row> Rows = Read();

    public static ulong Hash(string text)
    {
        var hash = 14695981039346656037;
        foreach (var b in Encoding.UTF8.GetBytes(text.ToLowerInvariant()))
            hash = unchecked((hash ^ b) * 1099511628211);
        return hash;
    }

    // -1 = not one of the game's
    public static int Model(string name) => Models.TryGetValue(name, out var model) ? model : -1;

    public static bool HasModel(int model) => Ids.Contains(model);

    public static string Name(int model)
    {
        foreach (var (name, id) in Models)
        {
            if (id == model)
                return name;
        }
        return null;
    }

    // id null = whatever is behind it
    public static bool Has(ModPart part, int model, byte chassis, byte value, ulong? id = null)
    {
        if (!Rows.TryGetValue((model, chassis), out var row))
            return false;
        switch (part)
        {
            case ModPart.Car:
                return id == null || row.Cars.Contains(id.Value);
            case ModPart.Front:
                return value == chassis || Any(row.Fronts, value, id);
            default:
                return value == 0 || Any(row.Engines, value, id);
        }
    }

    public static bool Has(ModPiece piece) => Has(piece.Part, piece.Model, piece.Chassis, piece.Value, piece.Id);

    private static bool Any(HashSet<(byte, ulong)> parts, byte value, ulong? id)
    {
        if (id != null)
            return parts.Contains((value, id.Value));
        foreach (var (v, _) in parts)
        {
            if (v == value)
                return true;
        }
        return false;
    }

    private static Dictionary<(int, int), Row> Read()
    {
        var rows = new Dictionary<(int, int), Row>();
        foreach (var line in Table.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length < 6)
                continue;
            var model = int.Parse(words[1], CultureInfo.InvariantCulture);
            Models[words[0]] = model;
            Ids.Add(model);
            var row = rows[(model, int.Parse(words[2], CultureInfo.InvariantCulture))] = new Row();
            foreach (var id in words[3].Split(','))
                row.Cars.Add(ulong.Parse(id, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            Fill(row.Fronts, words[4]);
            Fill(row.Engines, words[5].Trim());
        }
        return rows;
    }

    private static void Fill(HashSet<(byte, ulong)> parts, string text)
    {
        if (text == "-")
            return;
        foreach (var part in text.Split(','))
        {
            var at = part.IndexOf(':');
            parts.Add((byte.Parse(part[..at], CultureInfo.InvariantCulture), ulong.Parse(part[(at + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
        }
    }

    private const string Table = @"
        sannis_sykina_GTSR_1998 1 2 d2a9ca008eeeac42 2:f6d320df3748f111 2:e96c1f1a14293246
        sannis_sykina_GTSR_1998 1 30 a3a4359568075545 30:c018544e740d458a 21:a733dc2ec3c83b51,2:a733dc2ec3c83b51
        sannis_livisa_2door_180RS_hatch_1989 2 3 6b20323d2d4efdd9,c0bc1cd8709989a2 3:1efd8a41a9925dd3 1:a650dcead09606aa,2:392dee7fa359868b,3:5f5d71337bccfb6f
        sannis_livisa_2door_200RS_hatch_1989 3 3 61f734c39565c63a,3d3970eb6167b7d8 3:1efd8a41a9925dd3 1:a650dcead09606aa,2:392dee7fa359868b,3:5f5d71337bccfb6f
        sannis_livisa_2door_180RS_coupe_1989 4 4 cea736bb7fbfa34d,36730afea6c689c5 4:c1eab33f03e5af52 1:8bc78b0938ce804e,3:5f5d71337bccfb6f,2:392dee7fa359868b
        sannis_livisa_coupe_1999_spec_S 6 6 654efce26604e588,412eb1a4578756d0 6:bb693968521c6a92 9:b844901c96f9e04e,1:b844901c96f9e04e,2:0ef029b48f09dd26
        sannis_livisa_coupe_1999_spec_R 7 6 44efac7ec2cfd77d,58e0b57d3653d3a9 6:bb693968521c6a92 9:b844901c96f9e04e,1:b844901c96f9e04e,2:0ef029b48f09dd26
        kymoto_sprecia_T 8 7 d029da35136725fa,9b38fd0910403b4d 7:d04bb7510e3e9ac0 3:992215edb5a3549a
        kymoto_orian_T 9 8 423d0a961cb1c9de,97e054afeed34291 8:79e1292db1a4712a 3:992215edb5a3549a
        kymoto_curina_T 10 9 f3522da7fcc886c8,5e2b73847ed04096 9:ff5dce3e92f8941b 3:992215edb5a3549a
        korschen_911_1989_1994 14 10 8a04a6e6df8a0df3,e3087692eac28913,d5c42b8ebf0cd048 10:5c9e0cd6c8601170,10:9a1a57055474366c 4:e96c1f1a14293246,4:f938c9c571a556b1
        korschen_911_turbo_1989_1994 15 10 1f3fb765ece705ed 11:16c2833e988bd7c0,14:d4ddcd230e13aad3,15:cdc855e61d42e6f0 4:e96c1f1a14293246
        korschen_911_turbo_1989_1994 15 11 cf006741a470988b,4770404ac8059e37 11:16c2833e988bd7c0,14:d4ddcd230e13aad3,15:cdc855e61d42e6f0,11:0b228d35631e831b 4:e96c1f1a14293246,4:ae3dcef6121aa6c1
        korschen_911_turbo_1989_1994 15 14 cd0c4780b7d3045f 14:d4ddcd230e13aad3 4:e96c1f1a14293246
        sannis_sykina_GTS_1998 16 12 86bd543e954163ef,192cd4bb5f17a0a8,0d7b7ce568fab299 12:e9e8b0f8767c0d94,12:1e425139143f1100 20:87431a71e093fcaf,2:87431a71e093fcaf,11:f69fc582d5fddfc0,2:f69fc582d5fddfc0,21:a733dc2ec3c83b51,2:a733dc2ec3c83b51,9:4ea25cf15f27d7be,1:4ea25cf15f27d7be,1:5b473a20148a148c
        sannis_sykina_GTE_1998 17 13 acc5c9dff37341f7,f310e9c88c9d7c4b 13:cf609d127eb4df80 11:f69fc582d5fddfc0,2:f69fc582d5fddfc0,21:a733dc2ec3c83b51,2:a733dc2ec3c83b51,9:4ea25cf15f27d7be,1:4ea25cf15f27d7be,1:5b473a20148a148c
        korschen_911_GEM_1989_1994 18 16 987c5dd9e4372fd2,7c43fc2635566324 16:fb8bf9f55dc8813a,16:1f14dfe7d12d91d6 4:e96c1f1a14293246,4:ae3dcef6121aa6c1
        korschen_911_STR_1989_1994 19 11 c8a0b910079d243d 11:0897253614d17921 4:ae3dcef6121aa6c1
        korschen_911_KOE_1989_1994 20 17 56c15f7ed4d24106 17:9001a926c0e0a131 4:ae3dcef6121aa6c1
        korschen_911_FLA_1989_1994 22 15 f7e9b94d6678bd50 15:cdc855e61d42e6f0 4:e96c1f1a14293246
        sannis_livisa_coupe_1999_spec_R_STARTERCAR 23 6 bcb33082aa7ab604 6:bb693968521c6a92 2:0ef029b48f09dd26
        sannis_livisa_vert_1999_spec_S 24 19 eacfc5c31a0efbb0 6:bb693968521c6a92 9:b844901c96f9e04e,1:b844901c96f9e04e,2:0ef029b48f09dd26
        sannis_livisa_coupe_1994 25 18 3743ba3549e02f67,2b123ab6ec69339d 18:fe8a68f203260adb 9:e8ef3f2aec4df50f,1:e8ef3f2aec4df50f,2:5114440b178c4195,3:c51ffcb7d79ac104
        kymoto_sprecia_T_FL 26 7 8643985cef25267a,6fb7551e8f78a412 7:d04bb7510e3e9ac0 3:992215edb5a3549a
        kymoto_orian_T_FL 27 8 e1c2b7a8985ae90e,077cab02fdbb6721 8:79e1292db1a4712a 3:992215edb5a3549a
        kymoto_curina_T_FL 28 9 2ad591177b651154,2de34148570e1989 9:ff5dce3e92f8941b 3:992215edb5a3549a
        sannis_livisa_coupe_1997 32 20 885e5a48ae8e2093,0cf72d4fbf199229 20:08a905e85d24a262 9:e8ef3f2aec4df50f,1:e8ef3f2aec4df50f,2:5114440b178c4195,3:c51ffcb7d79ac104
        tobimizu_wasp_1996 33 21 ffe8d01264807f74 21:a3d2fdf9ae858355 5:0fc07a81e5353102
        kymoto_sorana_hatch_L_1983_1987 34 21 e0db14697faf5e6b,13b74e566fb1fa97 21:66dea130dc893f9d 6:137d086d3e919c7d,1:c2dda63a7a4df9f5,7:41f0c6f73325a79b
        kymoto_sorana_hatch_T_1983_1987 35 21 c475c045d4825323,79b9c792836daa6b 21:4e25431c51b48ef6 6:137d086d3e919c7d,1:c2dda63a7a4df9f5,7:41f0c6f73325a79b
        kymoto_sorana_coupe_L_1983_1987 36 22 f00d55f51b434466,49196ed62507aed5 22:66dea130dc893f9d 6:137d086d3e919c7d,1:c2dda63a7a4df9f5,7:41f0c6f73325a79b
        kymoto_sorana_coupe_T_1983_1987 37 22 8904eec40b4cd5a3,c2e5532d4d3d64d1 22:4e25431c51b48ef6 6:137d086d3e919c7d,1:c2dda63a7a4df9f5,7:41f0c6f73325a79b
        sannis_sykina_GTSR_1989 38 24 6a87eb1ab6163d80 24:329fe2f864a8f5b7 2:100e29e26ab75e23
        sannis_sykina_GTS_1989 39 25 b96de89b98705c7e,28b768aa854d4b83 25:7312215de9d36c5e 8:7c39f35b810ca55c,2:100e29e26ab75e23
        sannis_sykina_GTE_1989 40 26 a97e68c52067611c,558b55d3785fe4c0 26:7312215de9d36c5e 8:7c39f35b810ca55c,2:100e29e26ab75e23
        sannis_sykina_GTSR_1995 41 27 328f64d97735332b 27:54d12ec35055eb29 20:87431a71e093fcaf,2:87431a71e093fcaf
        sannis_sykina_GTS_1995 42 28 29e5634ee47644ac,a5dce2575e5cbc35 28:cc0b50439647862b 17:138107fb4391a6a9,2:138107fb4391a6a9,9:01d3326375688d29,1:01d3326375688d29,1:48d872295cb1a968
        sannis_sykina_GTE_1995 43 29 064520f2d1ce7549,063e168722d72d82 29:915b318b5394a77c 17:138107fb4391a6a9,2:138107fb4391a6a9,9:01d3326375688d29,1:01d3326375688d29,1:48d872295cb1a968
        kymoto_sprecia_1992_1995_T 44 31 2f19773335068292,d6c98cb27b2b08dc 31:046c934803215a70 10:8db6e3ef3f5d34b4,3:8db6e3ef3f5d34b4
        kymoto_orian_1992_1995_T 45 32 0d1526245d1a5917,c80cb50ec215eb64 32:567759fd26a6f02c 10:8db6e3ef3f5d34b4,3:8db6e3ef3f5d34b4
        kymoto_curina_1992_1995_T 46 33 95b186fa20f69a8e,242f29ae64765474 33:a4dd4abf6b1473b2 10:8db6e3ef3f5d34b4,3:8db6e3ef3f5d34b4
        korschen_911_1975_1988 47 34 313eb3d4d6931e3a 34:3dde3577eb1aa360 4:96686dc2f9bfc02e
        korschen_911_turbo_1975_1988 48 35 01ecaaac23686ea3 35:ee88a34f864ae9af,36:24a231585cffb09c 4:3971bc06addd0a9e
        sannis_sykina_GTE_1968_1972 51 38 737597c78f4381c2 38:bb1441b8bd1962f3 3:e9aedcbf1f120a61
        sannis_sykina_GTS_1968_1972 52 39 4b6db0ee81f6109a 39:da34be0e9855c437 3:e9aedcbf1f120a61
        sannis_sykina_GTSR_1968_1972 53 40 9c93b50fb5cadb28 40:da34be0e9855c437 3:e9aedcbf1f120a61
        mazda_rx7_FD3S_TEMP_NAME 54 41 2f3c4931eeaacddc 41:e5ff700583253dd0 12:3afb8b79b4709e37,1:3afb8b79b4709e37,9:26cbaae7313206f5,1:26cbaae7313206f5,1:9a7fc6a7bb95ddc6,2:3be52299a993d3b8,10:86ea7a41fd3f4732,3:86ea7a41fd3f4732,3:dc0673a790684364
        honda_NSX_NA1_TEMP_NAME 56 43 d299d9958d37ba37 43:7c0d7eb09329fb13 14:5e412d59daf8e5f9,1:5e412d59daf8e5f9
        honda_NSX_NA2_TEMP_NAME 57 44 f18edb7da60c1331 44:957222700e2dd164 14:5e412d59daf8e5f9,1:5e412d59daf8e5f9
        sannis_Z33_TEMP_NAME 58 45 2ad6145a7d06b567 45:f9ab01e296ba9aa6 3:9068296eeaf39e0e
        ferrari_F360_TEMP_NAME 59 46 92deb4def5babd5c 46:c8c6dd0f07538412 13:d99b23e84ff0511d,1:d99b23e84ff0511d
        ferrari_F360_CAB_TEMP_NAME 60 47 14f8a16a106cff25 47:0c6e80988efc1ff5 13:35414880ad1120fb,1:35414880ad1120fb
        sannis_livisa_vert_1989 65 52 6712a6ef528258dd 52:c1eab33f03e5af52 1:8bc78b0938ce804e,3:5f5d71337bccfb6f,2:392dee7fa359868b
        honda_NSX_NA1_MUGEN_TEMP_NAME 66 53 a1ae66eae3dc0423 53:f54bb2aa4df01071 14:5e412d59daf8e5f9,1:5e412d59daf8e5f9
        honda_NSX_NA1_SOR360_TEMP_NAME 67 54 de8899379185941b 54:2fee7faf4f2c5006 14:5e412d59daf8e5f9,1:5e412d59daf8e5f9
        honda_NSX_NA1_THREAT_TEMP_NAME 68 55 1d85a96332197d28 55:4e8bc88b200d1bde,57:27c268cd092f920a 14:5e412d59daf8e5f9,1:5e412d59daf8e5f9
        honda_NSX_NA2_VSF_TEMP_NAME 69 1 ac5c0d790bec5c8a 1:ca51db4e10d63dbe 14:5e412d59daf8e5f9,1:5e412d59daf8e5f9
        sannis_livisa_2door_200RS_coupe_1989 70 4 02ae9bbf08c73a90,196cb25ab239d635 4:c1eab33f03e5af52 1:8bc78b0938ce804e,3:5f5d71337bccfb6f,2:392dee7fa359868b
        sannis_sykina_GTE_1989_ZENKI 71 26 de62b1ed851356d3 26:7312215de9d36c5e 8:7c39f35b810ca55c,2:100e29e26ab75e23
        sannis_sykina_GTSR_1998_SINMO 72 30 eaf3dd725c1e5887 30:c018544e740d458a 19:a733dc2ec3c83b51,2:a733dc2ec3c83b51
        sannis_sykina_GTSR_1998_VSPEC 73 30 f0b1412684ae0490 30:c018544e740d458a 21:a733dc2ec3c83b51,2:a733dc2ec3c83b51
        sannis_sykina_GTS_1998_SINMO 74 12 83c08c29d641b23b 12:1e425139143f1100 11:f69fc582d5fddfc0,2:f69fc582d5fddfc0,21:a733dc2ec3c83b51,2:a733dc2ec3c83b51,9:4ea25cf15f27d7be,1:4ea25cf15f27d7be,1:5b473a20148a148c
        sannis_sykina_GTSR_1995_SINMO 75 27 f212c9e22d5a723e 27:54d12ec35055eb29 18:87431a71e093fcaf,2:87431a71e093fcaf
        sannis_sykina_GTSR_1989_SINMO 76 24 a21d569215ce3e03 24:329fe2f864a8f5b7 2:100e29e26ab75e23
        sannis_sykina_GTS_1989_SINMO 77 25 7cf1b22a6396062e 25:7312215de9d36c5e 11:fcb7a98a079cc12d,2:fcb7a98a079cc12d,2:100e29e26ab75e23
        sannis_sykina_GTSR_1995_WAGON 78 27 627906ec70f6702c 27:54d12ec35055eb29 20:87431a71e093fcaf,2:87431a71e093fcaf
        sannis_sykina_GTSR_1989_A450 79 24 7bdc129622e41fa8 24:64dbe8447e405a57 2:100e29e26ab75e23
        sannis_sykina_GTSR_1995_VILLAIN 80 27 ac642ec8228075bc 27:b9ee1178a604a90b 20:547140d2e9c66f7d,2:547140d2e9c66f7d
        sannis_sykina_GTE_1995_AUTECH 81 29 28968a2d5f230f10,10e8c293613632a4 29:87b63ce8922d9e21 20:87431a71e093fcaf,2:87431a71e093fcaf
        kymoto_sprecia_1992_1995_T_FL 82 31 6eeeea2974881617,d82e94a319388439 31:046c934803215a70 10:8db6e3ef3f5d34b4,3:8db6e3ef3f5d34b4
        kymoto_orian_1992_1995_T_FL 83 32 6a9c41e6c46486f3,d2936eddcd2521df 32:567759fd26a6f02c 10:8db6e3ef3f5d34b4,3:8db6e3ef3f5d34b4
        kymoto_curina_1992_1995_T_FL 84 33 2ead3e9636bf6f62,d1879fc8b3acd9ad 33:a4dd4abf6b1473b2 10:8db6e3ef3f5d34b4,3:8db6e3ef3f5d34b4
";
}
