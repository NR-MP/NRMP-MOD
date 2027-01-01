#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using BepInEx.Logging;
using PlanetJem.Multiplayer;
using PlanetJem.Walk;
using UnityEngine;

namespace NightRunnersMP;

// a pose is one of the game's own clips, played whole as the game plays it, sampled onto the body after its animator has run.
// every character shares one humanoid rig, so any clip fits any of them
internal static class Poses
{
    public enum Prop : byte { None, Cigarette, Phone, Flashlight }

    public readonly struct Pose
    {
        public readonly byte Id;
        public readonly string Name;
        public readonly string Clip;
        // plays through and ends, the others loop
        public readonly bool Once;
        public readonly Prop Prop;

        public Pose(byte id, string name, string clip, bool once = false, Prop prop = Prop.None)
        {
            Id = id;
            Name = name;
            Clip = clip;
            Once = once;
            Prop = prop;
        }
    }

    // ids are the wire, append only. 7 to 16 were frames cut out of the walking clips, 5 the start signal whose clip has no length, gone
    public static readonly Pose[] All =
    {
        new(3, "Stand", "mixamo.com"),
        new(1, "Smoke", "emo0007-Standing smoking", prop: Prop.Cigarette),
        new(4, "Put it out", "Cigarette_v01_02_smoke_cigarette_putout_steponbud_kicktoside", true),
        new(2, "On the phone", "mobile_stand_m", prop: Prop.Phone),
        new(6, "Crouch", "A_Idle_Crouching_Masc"),
    };

    private sealed class Held
    {
        public CharacterAvatar Avatar;
        public byte Pose;
        public float Since;
        public GameObject[] Shown = Array.Empty<GameObject>();
    }

    private const int MaxSlots = 64;
    private const float WalkedOff = 0.4f;
    private const float ClipSearchSeconds = 2f;

    public static ConfigEntry<bool> Enabled;
    private static ManualLogSource _log;
    private static byte _mine;
    private static float _since;
    private static readonly byte[] Theirs = new byte[MaxSlots];
    private static readonly Dictionary<string, AnimationClip> Clips = new();
    private static readonly Dictionary<int, Held> Holding = new();
    private static readonly Dictionary<string, float> Yaws = new();
    private static readonly HashSet<string> Warned = new();
    private static float _nextSearch;
    private static float _nextSweep;
    private static bool _keepRoot = true;
    private static Light _lamp;
    private static string _testClip;
    private static float _testAt;

    public static bool On => Enabled != null && Enabled.Value;
    public static byte Mine => _mine;
    public static bool CanPose => On && WalkBody.Current is { } body && body.HasBody && body.IsWalking;

    public static void Install(ConfigFile config, ManualLogSource log)
    {
        _log = log;
        Enabled = config.Bind("Poses", "Enabled", true, "Strike a pose on foot from the phone and see the poses of others.");
    }

    public static byte[] Blob() => On && _mine != 0 ? new[] { _mine } : Array.Empty<byte>();

    public static void Read(byte slot, byte[] blob)
    {
        if (slot < MaxSlots)
            Theirs[slot] = blob.Length > 0 ? blob[0] : (byte)0;
    }

    public static void Forget(byte slot)
    {
        if (slot < MaxSlots)
            Theirs[slot] = 0;
    }

    public static void Strike(byte pose)
    {
        if (pose == _mine)
            return;
        _mine = pose;
        _since = Time.time;
        _log.LogInfo(pose != 0 ? $"Poses: holding {NameOf(pose)}" : "Poses: back to normal");
    }

    public static string NameOf(byte pose) => Find(pose) is { } found ? found.Name : "?";

    private static Pose? Find(byte pose)
    {
        foreach (var known in All)
            if (known.Id == pose)
                return known;
        return null;
    }

    public static void Tick()
    {
        if (_mine == 0)
            return;
        var body = WalkBody.Current;
        if (!On || body == null || !body.HasBody || !body.IsWalking || body.PlanarVelocity.magnitude > WalkedOff)
            Strike(0);
        else if (Find(_mine) is { Once: true } once && Clips.TryGetValue(once.Clip, out var clip) && clip != null && Time.time - _since > clip.length)
            Strike(0);
    }

    // after the animators, or they would write over it
    public static void Late(NetAvatars avatars)
    {
        var body = WalkBody.Current;
        if (body != null && body.body_ != null)
            Apply(body.body_, On ? _mine : (byte)0);
        var remotes = avatars?.remotes_;
        for (var slot = 0; remotes != null && slot < remotes.Length && slot < MaxSlots; slot++)
        {
            var avatar = remotes[slot]?.Avatar;
            if (avatar != null)
                Apply(avatar, On ? Theirs[slot] : (byte)0);
        }
        if (Time.unscaledTime >= _nextSweep)
        {
            _nextSweep = Time.unscaledTime + 10f;
            foreach (var gone in Holding.Where(h => h.Value.Avatar == null).Select(h => h.Key).ToList())
                Holding.Remove(gone);
        }
    }

    private static void Apply(CharacterAvatar avatar, byte pose)
    {
        var key = avatar.GetInstanceID();
        Holding.TryGetValue(key, out var held);
        var animator = avatar.animator_;
        var wanted = pose != 0 ? Find(pose) : null;
        var testing = _testClip != null;
        var clip = animator == null ? null : testing ? Clip(_testClip) : wanted is { } w ? Clip(w.Clip) : null;
        if (clip == null)
        {
            if (held != null)
            {
                Show(held, null, Prop.None);
                Holding.Remove(key);
            }
            return;
        }
        var root = animator.transform;
        var position = root.localPosition;
        var rotation = root.localRotation;
        if (held == null)
            Holding[key] = held = new Held { Avatar = avatar };
        if (held.Pose != pose)
        {
            held.Pose = pose;
            held.Since = Time.time;
            Show(held, avatar, testing ? Prop.None : wanted.Value.Prop);
        }
        var at = testing ? _testAt : wanted.Value.Once ? Time.time - held.Since : -1f;
        var hips = animator.GetBoneTransform(HumanBodyBones.Hips);
        var turned = _keepRoot && hips != null ? StartYaw(clip, animator, root) : 0f;
        clip.SampleAnimation(animator.gameObject, at >= 0f ? Mathf.Min(at, clip.length) : Time.time % Mathf.Max(clip.length, 0.01f));
        // the clips carry root motion, the game moves the body itself
        if (_keepRoot)
        {
            root.localPosition = position;
            root.localRotation = rotation;
            // and some wander off inside the clip, the hips stay over the feet spot
            if (hips != null)
            {
                hips.RotateAround(hips.position, root.up, -turned);
                var off = root.InverseTransformPoint(hips.position);
                hips.position -= root.TransformVector(new Vector3(off.x, 0f, off.z));
            }
        }
    }

    // some clips start turned away (smoking faces backwards), the animator takes that out when it plays one and sampling doesn't
    private static float StartYaw(AnimationClip clip, Animator animator, Transform root)
    {
        if (Yaws.TryGetValue(clip.name, out var yaw))
            return yaw;
        var left = animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg);
        var right = animator.GetBoneTransform(HumanBodyBones.RightUpperLeg);
        if (left != null && right != null)
        {
            var position = root.localPosition;
            var rotation = root.localRotation;
            clip.SampleAnimation(animator.gameObject, 0f);
            root.localPosition = position;
            root.localRotation = rotation;
            var facing = Vector3.Cross(root.InverseTransformVector(right.position - left.position), Vector3.up);
            yaw = Mathf.Atan2(facing.x, facing.z) * Mathf.Rad2Deg;
        }
        Yaws[clip.name] = yaw;
        _log.LogInfo($"Poses: clip '{clip.name}' starts turned {yaw:0} degrees");
        return yaw;
    }

    // the game hides the npc props on a walking body, a pose gets its own back
    private static void Show(Held held, CharacterAvatar avatar, Prop prop)
    {
        foreach (var shown in held.Shown)
            if (shown != null)
                shown.SetActive(false);
        held.Shown = Array.Empty<GameObject>();
        if (prop == Prop.None || avatar == null || avatar.Model == null)
            return;
        var npc = avatar.Model.GetComponentInChildren<character_animController>(true);
        if (npc == null)
            return;
        var items = prop switch
        {
            Prop.Cigarette => new[] { npc.item_cigHand },
            Prop.Phone => new[] { npc.item_phoneHand },
            Prop.Flashlight => new[] { npc.item_flashLight },
            _ => Array.Empty<GameObject>(),
        };
        held.Shown = items.Where(i => i != null).ToArray();
        foreach (var item in held.Shown)
            item.SetActive(true);
    }

    public static AnimationClip Clip(string name)
    {
        if (Clips.TryGetValue(name, out var clip) && clip != null)
            return clip;
        if (Time.unscaledTime < _nextSearch)
            return null;
        _nextSearch = Time.unscaledTime + ClipSearchSeconds;
        foreach (var loaded in Resources.FindObjectsOfTypeAll<AnimationClip>())
            if (loaded != null && !string.IsNullOrEmpty(loaded.name))
                Clips[loaded.name] = loaded;
        if (Clips.TryGetValue(name, out clip) && clip != null)
            return clip;
        if (Warned.Add(name))
            _log.LogWarning($"Poses: the game has no clip '{name}' loaded");
        return null;
    }

    // rig: mp PoseTest state | list | clips | strike:<id> | them:<slot>:<id> | clip:<name>[:<seconds>] | root:<0|1> | lamp:<intensity>
    public static string Test(string what)
    {
        var a = what.Split(':');
        switch (a[0])
        {
            case "list":
                return string.Join(", ", All.Select(p => $"{p.Id} {p.Name}"));
            case "clips":
                _nextSearch = 0f;
                Clip("");
                return $"{Clips.Count} clips: " + string.Join(", ", Clips.Where(c => c.Value != null).Select(c => $"{c.Key} {c.Value.length:0.00}s{(c.Value.isHumanMotion ? "" : " generic")}").OrderBy(c => c));
            case "strike":
                _testClip = null;
                Strike(byte.Parse(a[1]));
                break;
            case "them":
                Theirs[int.Parse(a[1])] = byte.Parse(a[2]);
                break;
            case "clip":
                _testClip = a[1].Length > 0 ? a[1] : null;
                _testAt = a.Length > 2 ? float.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture) : -1f;
                break;
            case "lamp":
                if (_lamp == null)
                {
                    _lamp = new GameObject("nrmp pose lamp").AddComponent<Light>();
                    _lamp.type = LightType.Point;
                    _lamp.range = 20f;
                }
                _lamp.intensity = float.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture);
                _lamp.transform.position = Camera.main.transform.position + Vector3.up * 0.5f;
                break;
            case "root":
                _keepRoot = a[1] != "0";
                break;
        }
        var body = WalkBody.Current;
        var missing = All.Where(p => !Clips.TryGetValue(p.Clip, out var c) || c == null).Select(p => p.Name).ToList();
        return $"on {On}, can pose {CanPose}, mine {_mine} {(_mine != 0 ? NameOf(_mine) : "")}, test clip {_testClip ?? "none"} at {_testAt}, keep root {_keepRoot}, body {(body == null ? "none" : $"walking {body.IsWalking} has body {body.HasBody} speed {body.PlanarVelocity.magnitude:0.00}")}, holding {Holding.Count}, " +
            $"theirs {string.Join(",", Enumerable.Range(0, MaxSlots).Where(i => Theirs[i] != 0).Select(i => $"{i}={Theirs[i]}"))}, clips known {Clips.Count}, missing {(missing.Count == 0 ? "none" : string.Join("/", missing))}";
    }
}
#endif
