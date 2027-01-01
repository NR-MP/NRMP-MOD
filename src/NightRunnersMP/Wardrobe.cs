#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using BepInEx.Configuration;
using BepInEx.Logging;
using PlanetJem.Multiplayer;
using PlanetJem.Walk;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.Rendering;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace NightRunnersMP;

// the game's characters are one mesh each, but most are made of loose pieces on the same skeleton.
// an outfit names a character per piece, and each one is drawn by its own renderer limited to that piece
internal static class Wardrobe
{
    public const int Head = 0, Hair = 1, Top = 2, Legs = 3, Shoes = 4;
    public const int Size = WardrobeParts.Slots * 2;
    public const byte Nothing = 254;
    private const string ExtraName = "nrmp_outfit";
    private const int MaxSlots = 64;

    public static readonly string[] SlotNames = { "Head", "Hair", "Top", "Pants", "Shoes" };

    public static ConfigEntry<bool> Enabled;
    public static ConfigEntry<string> Worn;

    public readonly struct Option
    {
        public readonly byte Crew;
        public readonly byte Index;
        public readonly string Name;
        public readonly int Shape;
        public readonly string Texture;

        public Option(byte crew, byte index, string name, int shape = 0, string texture = "")
        {
            Crew = crew;
            Index = index;
            Name = name;
            Shape = shape;
            Texture = texture;
        }
    }

    private sealed class Donor
    {
        public AsyncOperationHandle<GameObject> Handle;
        public bool Done;
        public Mesh Mesh;
        public Material Material;
    }

    private sealed class Dressed
    {
        public CharacterAvatar Avatar;
        public SkinnedMeshRenderer Body;
        public Mesh OwnMesh;
        public Material[] OwnMaterials;
        public byte[] Outfit;
        public readonly List<GameObject> Extras = new();
    }

    private static ManualLogSource _log;
    private static ConfigEntry<string> _lastMix;
    private static List<(byte Crew, byte Index, string Guid, string Name)> _roster;
    private static bool _learned;
    private static byte[] _mine = Array.Empty<byte>();
    private static readonly byte[][] _theirs = new byte[MaxSlots][];
    private static readonly Dictionary<int, Donor> Donors = new();
    private static readonly Dictionary<int, Dressed> Worn_ = new();
    private static readonly Dictionary<(int Mesh, int Mask), Mesh> Limited = new();
    private static readonly HashSet<string> Warned = new();
    private static List<Option>[] _options;
    private static bool _loadingAll;
    private static Action _whenReady;
    private static Transform _doll;
    private static AvatarModelId _dollId;
    private static float _nextSweep;

    public static bool On => Enabled != null && Enabled.Value;

    public static void Install(ConfigFile config, ManualLogSource log)
    {
        _log = log;
        Enabled = config.Bind("Wardrobe", "Enabled", true, "Mix clothes from the game's characters and see the mixes of others.");
        Worn = config.Bind("Wardrobe", "Worn", "", "Head, hair, top, pants and shoes as crew:model each. Set in the game's pause menu, WARDROBE.");
        _lastMix = config.Bind("Wardrobe", "LastMix", Worn.Value, "The last mix worn, MIX AND MATCH in the wardrobe brings it back.");
        _mine = Parse(Worn.Value);
    }

    public static byte[] Blob() => On ? _mine : Array.Empty<byte>();

    public static void Read(byte slot, byte[] blob)
    {
        if (slot < MaxSlots)
            _theirs[slot] = blob.Length == Size ? blob : null;
    }

    public static void Forget(byte slot)
    {
        if (slot < MaxSlots)
            _theirs[slot] = null;
    }

    public static void Wear(byte[] outfit)
    {
        _mine = outfit ?? Array.Empty<byte>();
        Worn.Value = Text(_mine);
        if (_mine.Length > 0)
            _lastMix.Value = Worn.Value;
        _log.LogInfo(_mine.Length > 0 ? $"Wardrobe: wearing {Worn.Value}" : "Wardrobe: back to the character as it is");
    }

    public static byte[] Mine => _mine;

    // null until one was worn
    public static byte[] LastMix
    {
        get
        {
            var mix = Parse(_lastMix.Value);
            return mix.Length == Size ? mix : null;
        }
    }

    public static byte[] Theirs(byte slot) => slot < MaxSlots ? _theirs[slot] : null;

    // the character an outfit is built on
    public static AvatarModelId? Base(byte[] outfit)
    {
        foreach (var slot in new[] { Top, Legs, Head, Shoes, Hair })
            if (outfit[slot * 2] != Nothing)
                return new AvatarModelId { Crew = outfit[slot * 2], Index = outfit[slot * 2 + 1] };
        return null;
    }

    // null while it loads
    public static GameObject Prefab(byte crew, byte index)
    {
        var donor = Get(crew, index);
        return donor.Mesh != null ? donor.Handle.Result : null;
    }

    private static byte[] Parse(string text)
    {
        var parts = (text ?? "").Split(',');
        if (parts.Length != WardrobeParts.Slots)
            return Array.Empty<byte>();
        var outfit = new byte[Size];
        for (var i = 0; i < parts.Length; i++)
        {
            var pair = parts[i].Split(':');
            if (pair.Length != 2 || !byte.TryParse(pair[0], out outfit[i * 2]) || !byte.TryParse(pair[1], out outfit[i * 2 + 1]))
                return Array.Empty<byte>();
        }
        return outfit;
    }

    private static string Text(byte[] outfit)
    {
        var text = new StringBuilder();
        for (var i = 0; i + 1 < outfit.Length; i += 2)
            text.Append(i > 0 ? "," : "").Append(outfit[i]).Append(':').Append(outfit[i + 1]);
        return text.ToString();
    }

    private static int Key(byte crew, byte index) => crew << 8 | index;

    public static void Tick(NetAvatars avatars)
    {
        var body = WalkBody.Current;
        if (body != null && body.settings_ != null)
            Learn(body.settings_);
        PollDonors();
        if (body != null && body.body_ != null)
            Dress(body.body_, body.body_.Model, body.body_.ModelId, Blob());
        var remotes = avatars?.remotes_;
        for (var slot = 0; remotes != null && slot < remotes.Length && slot < MaxSlots; slot++)
        {
            var avatar = remotes[slot]?.Avatar;
            if (avatar != null)
                Dress(avatar, avatar.Model, avatar.ModelId, On ? _theirs[slot] : null);
        }
        if (_doll != null)
            Dress(null, _doll, _dollId, Blob());
        if (Time.unscaledTime >= _nextSweep)
        {
            _nextSweep = Time.unscaledTime + 10f;
            foreach (var gone in Worn_.Where(w => w.Value.Body == null).Select(w => w.Key).ToList())
                Worn_.Remove(gone);
        }
    }

    private static void PollDonors()
    {
        var pending = false;
        foreach (var donor in Donors.Values)
        {
            if (donor.Done)
                continue;
            if (!donor.Handle.IsDone)
            {
                pending = true;
                continue;
            }
            donor.Done = true;
            var prefab = donor.Handle.Status == AsyncOperationStatus.Succeeded ? donor.Handle.Result : null;
            var skin = prefab != null ? prefab.GetComponentInChildren<SkinnedMeshRenderer>(true) : null;
            if (skin == null)
                continue;
            donor.Mesh = skin.sharedMesh;
            donor.Material = skin.sharedMaterial;
        }
        if (_loadingAll && !pending)
        {
            _loadingAll = false;
            BuildOptions();
            var then = _whenReady;
            _whenReady = null;
            then?.Invoke();
        }
    }

    private static Donor Get(byte crew, byte index)
    {
        if (Donors.TryGetValue(Key(crew, index), out var donor))
            return donor;
        donor = new Donor { Done = true };
        Donors[Key(crew, index)] = donor;
        var at = Roster.FindIndex(r => r.Crew == crew && r.Index == index);
        if (at < 0)
            return donor;
        donor.Handle = Addressables.LoadAssetAsync<GameObject>((Il2CppSystem.String)Roster[at].Guid);
        donor.Done = false;
        return donor;
    }

    // the game only holds its character list while someone is on foot, so until then it is the list this build was made with
    private static List<(byte Crew, byte Index, string Guid, string Name)> Roster
    {
        get
        {
            if (_roster != null)
                return _roster;
            _roster = new List<(byte, byte, string, string)>();
            var numbers = new Dictionary<byte, int>();
            foreach (var (crew, index, guid) in WardrobeParts.Models)
            {
                numbers[crew] = numbers.TryGetValue(crew, out var number) ? number + 1 : 1;
                _roster.Add((crew, index, guid, $"{PlanetJem.Localization.Locale.GetCrewName((GodConstant.Race_Crews)crew)} {numbers[crew]}"));
            }
            return _roster;
        }
    }

    private static void Learn(AvatarSettings settings)
    {
        if (_learned)
            return;
        _learned = true;
        var live = new List<(byte, byte, string, string)>();
        var crews = settings.crews_;
        for (var c = 0; crews != null && c < crews.Count; c++)
        {
            var prefabs = crews[c]?.Prefabs;
            var name = PlanetJem.Localization.Locale.GetCrewName(crews[c].Crew);
            var number = 0;
            for (var i = 0; prefabs != null && i < prefabs.Count; i++)
                if (AvatarSettings.IsSet(prefabs[i]))
                    live.Add(((byte)crews[c].Crew, (byte)i, prefabs[i].AssetGUID, $"{name} {++number}"));
        }
        var built = Roster;
        var same = live.Count == built.Count;
        for (var i = 0; same && i < live.Count; i++)
            same = live[i].Item1 == built[i].Crew && live[i].Item2 == built[i].Index && live[i].Item3 == built[i].Guid;
        if (same || live.Count == 0)
            return;
        _log.LogWarning($"Wardrobe: this game has {live.Count} characters and not the {built.Count} this build knows, using the game's");
        _roster = live;
        // what was learned from the old list no longer holds
        _options = null;
        Donors.Clear();
        if (_loadingAll)
        {
            _loadingAll = false;
            WhenReady(_whenReady ?? (() => { }));
        }
    }

    private static bool Same(byte[] a, byte[] b) => a == b || (a != null && b != null && a.AsSpan().SequenceEqual(b));

    public static void Dress(CharacterAvatar avatar, Transform model, AvatarModelId self, byte[] outfit)
    {
        if (model == null)
            return;
        if (outfit != null && outfit.Length != Size)
            outfit = null;
        var key = model.gameObject.GetInstanceID();
        // Unity hands ids of destroyed models out again
        if (Worn_.TryGetValue(key, out var dressed) && dressed.Body == null)
        {
            Worn_.Remove(key);
            dressed = null;
        }
        if (dressed == null && outfit == null)
            return;
        if (dressed != null && Same(dressed.Outfit, outfit))
            return;
        if (dressed == null)
        {
            var skin = model.GetComponentInChildren<SkinnedMeshRenderer>(true);
            if (skin == null || skin.sharedMesh == null)
                return;
            dressed = new Dressed { Avatar = avatar, Body = skin, OwnMesh = skin.sharedMesh, OwnMaterials = skin.sharedMaterials };
            Worn_[key] = dressed;
        }
        try
        {
            if (!Apply(dressed, self, outfit))
                return;
        }
        catch (Exception e)
        {
            Warn($"Wardrobe: couldn't dress {model.name}: {e.Message}");
            Undress(dressed);
        }
        dressed.Outfit = outfit;
        if (avatar != null)
        {
            avatar.CollectRenderers();
            avatar.ApplyVisibility();
        }
    }

    private static void Undress(Dressed dressed)
    {
        foreach (var extra in dressed.Extras)
            if (extra != null)
                UnityEngine.Object.Destroy(extra);
        dressed.Extras.Clear();
        if (dressed.Body == null)
            return;
        dressed.Body.sharedMesh = dressed.OwnMesh;
        dressed.Body.sharedMaterials = dressed.OwnMaterials;
    }

    // false while a character it borrows from is still loading
    private static bool Apply(Dressed dressed, AvatarModelId self, byte[] outfit)
    {
        if (outfit == null)
        {
            Undress(dressed);
            return true;
        }
        var meshes = new Mesh[WardrobeParts.Slots];
        var materials = new Material[WardrobeParts.Slots];
        for (var slot = 0; slot < WardrobeParts.Slots; slot++)
        {
            byte crew = outfit[slot * 2], index = outfit[slot * 2 + 1];
            if (crew == Nothing)
                continue;
            if (crew == self.Crew && index == self.Index)
            {
                meshes[slot] = dressed.OwnMesh;
                materials[slot] = dressed.OwnMaterials.Length > 0 ? dressed.OwnMaterials[0] : null;
                continue;
            }
            var donor = Get(crew, index);
            if (!donor.Done)
                return false;
            meshes[slot] = donor.Mesh;
            materials[slot] = donor.Material;
        }
        for (var slot = 0; slot < WardrobeParts.Slots; slot++)
        {
            if (meshes[slot] == null || Splits(meshes[slot]))
                continue;
            // a welded character can't lend a piece, and wearing a piece over one would draw two bodies
            Warn($"Wardrobe: {meshes[slot].name} is one piece, an outfit that uses it is left off");
            Undress(dressed);
            return true;
        }
        // a hood that is up comes with no hair, anyone else's would poke through it
        if (meshes[Top] != null && WardrobeParts.Meshes[meshes[Top].name].Shapes[Hair] == 0)
            meshes[Hair] = null;
        Undress(dressed);
        var body = dressed.Body;
        var ownMaterial = dressed.OwnMaterials.Length > 0 ? dressed.OwnMaterials[0] : null;
        var done = 0;
        var own = 0;
        for (var slot = 0; slot < WardrobeParts.Slots; slot++)
        {
            if ((done & 1 << slot) != 0 || meshes[slot] == null)
                continue;
            var mask = 0;
            for (var other = slot; other < WardrobeParts.Slots; other++)
                if (meshes[other] == meshes[slot] && materials[other] == materials[slot])
                    mask |= 1 << other;
            done |= mask;
            if (meshes[slot] == dressed.OwnMesh && materials[slot] == ownMaterial)
            {
                own = mask;
                continue;
            }
            var extra = new GameObject(ExtraName);
            extra.layer = body.gameObject.layer;
            extra.transform.SetParent(body.transform.parent, false);
            extra.transform.localPosition = body.transform.localPosition;
            extra.transform.localRotation = body.transform.localRotation;
            extra.transform.localScale = body.transform.localScale;
            var skin = extra.AddComponent<SkinnedMeshRenderer>();
            skin.bones = body.bones;
            skin.rootBone = body.rootBone;
            skin.quality = body.quality;
            skin.updateWhenOffscreen = body.updateWhenOffscreen;
            skin.shadowCastingMode = body.shadowCastingMode;
            skin.receiveShadows = body.receiveShadows;
            skin.renderingLayerMask = body.renderingLayerMask;
            skin.localBounds = body.localBounds;
            Show(skin, meshes[slot], materials[slot], mask);
            skin.enabled = body.enabled;
            dressed.Extras.Add(extra);
        }
        Show(body, dressed.OwnMesh, ownMaterial, own);
        return true;
    }

    private static bool Splits(Mesh mesh) =>
        WardrobeParts.Meshes.TryGetValue(mesh.name, out var parts) && mesh.subMeshCount == 1 && mesh.GetIndexCount(0) == (uint)parts.Triangles * 3;

    private static void Show(SkinnedMeshRenderer skin, Mesh mesh, Material material, int mask)
    {
        var limited = Limit(mesh, mask);
        skin.sharedMesh = limited;
        var materials = new Material[limited.subMeshCount];
        for (var i = 0; i < materials.Length; i++)
            materials[i] = material;
        skin.sharedMaterials = materials;
    }

    // a copy that only draws the pieces in the mask. the copy shares nothing readable, only the index ranges change
    private static Mesh Limit(Mesh mesh, int mask)
    {
        var key = (mesh.GetInstanceID(), mask);
        if (Limited.TryGetValue(key, out var limited) && limited != null)
            return limited;
        var runs = new List<(int First, int Count)>();
        for (var slot = 0; mask != 0 && slot < WardrobeParts.Slots; slot++)
        {
            if ((mask & 1 << slot) == 0)
                continue;
            var of = WardrobeParts.Meshes[mesh.name].Runs[slot];
            for (var i = 0; i + 1 < of.Length; i += 2)
                runs.Add((of[i], of[i + 1]));
        }
        limited = UnityEngine.Object.Instantiate(mesh);
        limited.name = mesh.name;
        var whole = mesh.GetSubMesh(0);
        // nothing of it is worn: every submesh stays, empty
        if (runs.Count > 0)
            limited.subMeshCount = runs.Count;
        for (var i = 0; i < limited.subMeshCount; i++)
        {
            var part = runs.Count > 0 ? whole : limited.GetSubMesh(i);
            part.indexStart = runs.Count > 0 ? whole.indexStart + runs[i].First * 3 : part.indexStart;
            part.indexCount = runs.Count > 0 ? runs[i].Count * 3 : 0;
            limited.SetSubMesh(i, part, MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
        }
        Limited[key] = limited;
        return limited;
    }

    private static void Warn(string text)
    {
        if (Warned.Add(text))
            _log.LogWarning(text);
    }

    public static IReadOnlyList<(byte Crew, byte Index, string Guid, string Name)> Characters => Roster;

    public static bool Ready => _options != null;

    public static IReadOnlyList<Option> Options(int slot) => _options[slot];

    // loads every character once to learn which pieces exist, then calls back
    public static bool WhenReady(Action then)
    {
        if (Roster.Count == 0)
            return false;
        if (_options != null)
        {
            then();
            return true;
        }
        _whenReady = then;
        if (_loadingAll)
            return true;
        _loadingAll = true;
        foreach (var row in Roster)
            Get(row.Crew, row.Index);
        _log.LogInfo($"Wardrobe: loading {Roster.Count} characters to see what there is to wear");
        return true;
    }

    private static void BuildOptions()
    {
        _options = new List<Option>[WardrobeParts.Slots];
        for (var slot = 0; slot < WardrobeParts.Slots; slot++)
        {
            var seen = new HashSet<(int, string)>();
            var names = new Dictionary<string, int>();
            var list = _options[slot] = new List<Option>();
            if (slot == Hair)
                list.Add(new Option(Nothing, 0, "None"));
            foreach (var row in Roster)
            {
                var donor = Get(row.Crew, row.Index);
                if (donor.Mesh == null || !Splits(donor.Mesh))
                    continue;
                var shape = WardrobeParts.Meshes[donor.Mesh.name].Shapes[slot];
                var texture = donor.Material != null && donor.Material.mainTexture != null ? donor.Material.mainTexture.name : "";
                if (shape == 0 || !seen.Add((shape, texture)))
                    continue;
                var name = slot == Top ? Pretty(donor.Mesh.name) : row.Name;
                names[name] = names.TryGetValue(name, out var count) ? count + 1 : 1;
                list.Add(new Option(row.Crew, row.Index, names[name] == 1 ? name : $"{name} {names[name]}", shape, texture));
            }
        }
        _log.LogInfo($"Wardrobe: {string.Join(", ", _options.Select((o, slot) => $"{o.Count} {SlotNames[slot].ToLowerInvariant()}"))}");
    }

    // character_M_C1_DenimHoodieOpen -> Denim Hoodie Open
    private static string Pretty(string mesh)
    {
        var words = new List<string>();
        foreach (var word in mesh.Split('_', '.'))
        {
            if (word.Length == 0 || word == "character" || word == "M" || char.IsDigit(word[0]) || (word.Length == 2 && word[0] == 'C' && char.IsDigit(word[1])))
                continue;
            var spaced = new StringBuilder();
            for (var i = 0; i < word.Length; i++)
            {
                if (i > 0 && char.IsUpper(word[i]) && char.IsLower(word[i - 1]))
                    spaced.Append(' ');
                spaced.Append(i == 0 ? char.ToUpperInvariant(word[i]) : word[i]);
            }
            words.Add(spaced.ToString());
        }
        return words.Count > 0 ? string.Join(" ", words) : mesh;
    }

    // where a character's own piece is in the list. two characters with the same piece share one entry
    public static int At(int slot, byte crew, byte index)
    {
        var options = _options[slot];
        var at = options.FindIndex(o => o.Crew == crew && (crew == Nothing || o.Index == index));
        if (at >= 0 || crew == Nothing || !Donors.TryGetValue(Key(crew, index), out var donor) || donor.Mesh == null || !Splits(donor.Mesh))
            return at;
        var shape = WardrobeParts.Meshes[donor.Mesh.name].Shapes[slot];
        var texture = donor.Material != null && donor.Material.mainTexture != null ? donor.Material.mainTexture.name : "";
        return options.FindIndex(o => o.Shape == shape && o.Texture == texture);
    }

    public static void Preload() => WhenReady(() => { });

    public static string Test(string what)
    {
        var a = what.Split(':', 2);
        switch (a[0])
        {
            case "state":
                return $"on {On}, worn '{Text(_mine)}', characters {Roster.Count} ({(_learned ? "seen in the game" : "from the build")}), donors {Donors.Count} ({Donors.Values.Count(d => !d.Done)} loading, {Donors.Values.Count(d => d.Mesh != null)} with a mesh), dressed {Worn_.Count}: " +
                    string.Join("; ", Worn_.Values.Select(d => d.Body == null ? "gone" : $"{d.Body.transform.root.name}/{d.OwnMesh.name} {(d.Outfit == null ? "plain" : Text(d.Outfit))} extras {d.Extras.Count} body submeshes {d.Body.sharedMesh.subMeshCount}"));
            case "roster":
                return string.Join(";", Roster.Select(r => $"{r.Crew},{r.Index},{r.Guid}"));
            case "wear":
                Wear(Parse(a.Length > 1 ? a[1] : ""));
                return _mine.Length > 0 ? "worn" : "off";
            case "catalog":
                if (!Ready)
                    return WhenReady(() => { }) ? "loading" : "no settings yet";
                return string.Join(" | ", _options.Select((o, slot) => SlotNames[slot] + ": " + string.Join(", ", o.Select(x => $"{x.Name}={x.Crew}:{x.Index}"))));
            case "probe":
            {
                var id = a[1].Split(':');
                var donor = Get(byte.Parse(id[0]), byte.Parse(id[1]));
                if (!donor.Done)
                    return "loading, ask again";
                if (donor.Mesh == null)
                    return "no mesh";
                var mesh = donor.Mesh;
                var text = $"{mesh.name} readable {mesh.isReadable} submeshes {mesh.subMeshCount} indices {mesh.GetIndexCount(0)} verts {mesh.vertexCount} in table {WardrobeParts.Meshes.ContainsKey(mesh.name)} splits {Splits(mesh)} material {donor.Material?.name} texture {donor.Material?.mainTexture?.name}";
                if (Splits(mesh))
                {
                    var limited = Limit(mesh, 1 << Top);
                    text += $", top only: submeshes {limited.subMeshCount} first {limited.GetIndexStart(0)}+{limited.GetIndexCount(0)}";
                }
                return text;
            }
            case "driver":
                return Driver.Test(a.Length > 1 ? a[1] : "");
            case "doll":
            {
                if (_doll != null)
                    UnityEngine.Object.Destroy(_doll.gameObject);
                _doll = null;
                if (a.Length < 2)
                    return "gone";
                var id = a[1].Split(':');
                var donor = Get(byte.Parse(id[0]), byte.Parse(id[1]));
                if (!donor.Done)
                    return "loading, ask again";
                var prefab = donor.Handle.Status == AsyncOperationStatus.Succeeded ? donor.Handle.Result : null;
                if (prefab == null)
                    return "no such character";
                var camera = Camera.main;
                var copy = UnityEngine.Object.Instantiate(prefab);
                var distance = id.Length > 2 ? float.Parse(id[2], System.Globalization.CultureInfo.InvariantCulture) : 2.2f;
                var flat = camera.transform.forward;
                flat.y = 0;
                copy.transform.position = camera.transform.position + flat.normalized * distance - Vector3.up * 1.55f;
                copy.transform.rotation = Quaternion.LookRotation(-flat.normalized);
                foreach (var animator in copy.GetComponentsInChildren<Animator>(true))
                    animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                foreach (var light in copy.GetComponentsInChildren<Light>(true))
                    light.gameObject.SetActive(false);
                foreach (var figure in copy.GetComponentsInChildren<global::character_animController>(true))
                    if (figure.item_flashLight != null)
                        figure.item_flashLight.SetActive(false);
                var lamp = new GameObject("lamp").AddComponent<Light>();
                lamp.transform.SetParent(copy.transform, true);
                lamp.transform.position = camera.transform.position + Vector3.up * 0.3f;
                lamp.type = LightType.Point;
                lamp.range = 8f;
                lamp.intensity = id.Length > 3 ? float.Parse(id[3], System.Globalization.CultureInfo.InvariantCulture) : 4f;
                _doll = copy.transform;
                _dollId = new AvatarModelId { Crew = byte.Parse(id[0]), Index = byte.Parse(id[1]) };
                var skin = copy.GetComponentInChildren<SkinnedMeshRenderer>(true);
                return $"doll {copy.name} scale {copy.transform.lossyScale} bounds {skin?.bounds} layer {skin?.gameObject.layer}";
            }
            default:
                return "state | wear:c:i,c:i,c:i,c:i,c:i | wear | catalog | probe:c:i | doll:c:i[:distance] | doll";
        }
    }
}
#endif
