#if GAME_ONLINE
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BepInEx.Configuration;
using BepInEx.Logging;
using PlanetJem.GameCamera;
using PlanetJem.Multiplayer;
using PlanetJem.Walk;
using UnityEngine;

namespace NightRunnersMP;

// the game's driver is a flat black shape on the seat. this sits the player's character there in its place,
// in the outfit, with the hands on the wheel. the game has no sitting animation, so the pose is made here
internal static class Driver
{
    private const string HolderName = "nrmp_driver";
    private const int MaxSlots = 64;

    public static ConfigEntry<bool> Enabled;

    private sealed class Arm
    {
        public Transform Shoulder, Upper, Fore, Palm;
        public Quaternion UpperRest, ForeRest, PalmRest;
        public float Side;
        public Transform[] Hand;
        public Quaternion[] HandRest;
        public Vector3 Facing;
        public Transform[] Fingers;
        public Quaternion[] FingersRest;
    }

    private sealed class Seat
    {
        public bool Leaned;
        public float Lean;
        public CarLocalCustom Car;
        public RCC_CarControllerV3 Controller;
        public GameObject Shape;
        public Renderer[] Hidden;
        public bool Away;
        public GameObject Holder;
        public Transform Model;
        public AvatarModelId Id;
        public Transform Head;
        public Vector3 Top, TopAt;
        public Arm[] Arms;
        public Transform Wheel;
        public Vector3 WheelAxis;
        public Vector3 WheelCentre;
        public float WheelRadius;
        public Vector3 HandsFallback;
        public bool Own;
        public bool Passenger;
        public Transform[] Laps;
        public bool Seen;
        public float Tuned;
    }

    private static ManualLogSource _log;
    private static readonly Dictionary<(int Car, bool Passenger), Seat> Seats = new();
    private static readonly AvatarModelId?[] Known = new AvatarModelId?[MaxSlots];
    private static AvatarModelId? _me;
    private static bool _onFoot;

    // metres and degrees, set by hand against the game's own driver shape
    private static readonly Dictionary<string, float> Tune = new()
    {
        ["scale"] = 0.82f,
        ["recline"] = 30f,
        ["nod"] = 0.85f,
        // hair and caps above head_end
        ["hat"] = 0.17f,
        ["headUp"] = 0.04f,
        ["headForward"] = 0.075f,
        ["overWheel"] = 0.27f,
        ["behindWheel"] = 0.625f,
        ["thigh"] = 30f,
        ["splay"] = 7f,
        ["shin"] = 24f,
        ["foot"] = 35f,
        ["grip"] = 62f,
        ["reach"] = 0.037f,
        ["turn"] = 60f,
        ["elbowOut"] = 0.5f,
        ["rim"] = 0.93f,
        ["tube"] = 0.015f,
        ["palm"] = 0.016f,
        ["bend"] = 0.95f,
        ["shoulder"] = 25f,
        ["lean"] = 0.06f,
        ["curl"] = 68f,
        ["thumb"] = 35f,
        ["lap"] = 0.7f,
        ["lapUp"] = 0.08f,
    };
    private static float _tuned;
    private static Vector3? _view;
    private static bool _atWheel;
    private static int _viewOf;
    private static Light _lamp;

    public static void Install(ConfigFile config, ManualLogSource log)
    {
        _log = log;
        Enabled = config.Bind("Wardrobe", "Driver", true, "Sit your character behind the wheel in your outfit, and the other players in theirs.");
    }

    public static void Tick(RCC_CarControllerV3 mine, Dictionary<byte, Remote> remotes, GameNet net, FreeWalk walk, Ride ride, byte me)
    {
        _onFoot = walk.Out;
        var body = WalkBody.Current;
        if (body != null && body.body_ != null)
            _me = body.body_.ModelId;
        var walkers = net.Avatars?.remotes_;
        for (var slot = 0; walkers != null && slot < walkers.Length && slot < MaxSlots; slot++)
        {
            var avatar = walkers[slot]?.Avatar;
            if (avatar != null)
                Known[slot] = avatar.ModelId;
        }
        foreach (var seat in Seats.Values)
            seat.Seen = false;
        if (Wardrobe.On && Enabled.Value)
        {
            AvatarModelId? picked = CharacterPick.Picked ? new AvatarModelId { Crew = (byte)CharacterPick.Crew.Value, Index = (byte)CharacterPick.Index.Value } : _me;
            Keep(mine, Wardrobe.Blob(), picked, true, _onFoot);
            foreach (var remote in remotes.Values)
                if (remote.Id < MaxSlots)
                    Keep(remote.Controller != null ? remote.Controller : net.CarOf(remote.Id), Wardrobe.Theirs(remote.Id), Known[remote.Id], false, walk.OutOf(remote.Id));
            foreach (var (passenger, driver) in ride.Seated())
            {
                if (passenger >= MaxSlots || driver >= MaxSlots)
                    continue;
                var car = driver == me ? mine : remotes.TryGetValue(driver, out var other) && other.Controller != null ? other.Controller : net.CarOf(driver);
                if (passenger == me)
                    Keep(car, Wardrobe.Blob(), picked, true, false, true);
                else
                    Keep(car, Wardrobe.Theirs(passenger), Known[passenger], false, false, true);
            }
        }
        foreach (var gone in Seats.Where(s => !s.Value.Seen).Select(s => s.Key).ToList())
        {
            Drop(Seats[gone]);
            Seats.Remove(gone);
        }
    }

    public static void Forget(byte slot)
    {
        if (slot < MaxSlots)
            Known[slot] = null;
    }

    private static void Keep(RCC_CarControllerV3 controller, byte[] outfit, AvatarModelId? plain, bool own, bool away, bool passenger = false)
    {
        var car = controller != null ? controller.carLocal : null;
        var shape = car != null ? car.driverMesh : null;
        if (shape == null)
            return;
        if (outfit != null && outfit.Length != Wardrobe.Size)
            outfit = null;
        var id = outfit != null ? Wardrobe.Base(outfit) : plain;
        if (id == null)
            return;
        var key = (car.GetInstanceID(), passenger);
        Seats.TryGetValue(key, out var seat);
        if (seat != null && (seat.Holder == null || seat.Shape != shape || seat.Id != id.Value || seat.Tuned != _tuned))
        {
            Drop(seat);
            Seats.Remove(key);
            seat = null;
        }
        if (seat == null)
        {
            var prefab = Wardrobe.Prefab(id.Value.Crew, id.Value.Index);
            if (prefab == null)
                return;
            try
            {
                seat = Build(car, controller, shape, prefab, id.Value, own, passenger);
            }
            catch (Exception e)
            {
                _log.LogWarning($"Driver: couldn't seat crew {id.Value.Crew} model {id.Value.Index}: {e.Message}");
                return;
            }
            Seats[key] = seat;
        }
        seat.Seen = true;
        seat.Away = away;
        Wardrobe.Dress(null, seat.Model, seat.Id, outfit);
    }

    private static Seat Build(CarLocalCustom car, RCC_CarControllerV3 controller, GameObject shape, GameObject prefab, AvatarModelId id, bool own, bool passenger)
    {
        var seat = new Seat { Car = car, Controller = controller, Shape = shape, Id = id, Own = own, Passenger = passenger, Tuned = _tuned };
        var parent = shape.transform.parent != null ? shape.transform.parent : shape.transform;
        var holder = seat.Holder = new GameObject(HolderName);
        // built switched off, so nothing on the character wakes up before it is stripped
        holder.SetActive(false);
        holder.transform.SetParent(parent, false);
        var scale = parent.lossyScale;
        holder.transform.localScale = new Vector3(1f / scale.x, 1f / scale.y, 1f / scale.z);
        var body = controller.transform;
        holder.transform.rotation = body.rotation;
        var model = seat.Model = UnityEngine.Object.Instantiate(prefab, holder.transform, false).transform;
        model.localPosition = Vector3.zero;
        model.localRotation = Quaternion.identity;
        model.localScale *= Tune["scale"];

        foreach (var collider in model.GetComponentsInChildren<Collider>(true))
            UnityEngine.Object.DestroyImmediate(collider);
        foreach (var rigid in model.GetComponentsInChildren<Rigidbody>(true))
            UnityEngine.Object.DestroyImmediate(rigid);
        foreach (var behaviour in model.GetComponentsInChildren<Behaviour>(true))
            behaviour.enabled = false;
        var shown = shape.GetComponentInChildren<Renderer>(true);
        var bones = new Dictionary<string, Transform>();
        foreach (var child in model.GetComponentsInChildren<Transform>(true))
        {
            bones[child.name] = child;
            if (shown != null)
                child.gameObject.layer = shown.gameObject.layer;
            // what a character holds and its shadow blob
            if (child.GetComponent<MeshRenderer>() != null || child.name == "Blob_Shadow")
                child.gameObject.SetActive(false);
        }
        foreach (var skin in model.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            // the bounds are the standing character's
            skin.updateWhenOffscreen = true;
            if (shown != null)
                skin.renderingLayerMask = shown.renderingLayerMask;
        }

        Vector3 min = new(float.MaxValue, float.MaxValue, float.MaxValue), max = -min;
        var filter = shape.GetComponentInChildren<MeshFilter>(true);
        if (filter != null && filter.sharedMesh != null)
        {
            var bounds = filter.sharedMesh.bounds;
            for (var corner = 0; corner < 8; corner++)
            {
                var at = bounds.center + Vector3.Scale(bounds.extents, new Vector3((corner & 1) * 2 - 1, (corner >> 1 & 1) * 2 - 1, (corner >> 2 & 1) * 2 - 1));
                var inCar = body.InverseTransformPoint(filter.transform.TransformPoint(at));
                min = Vector3.Min(min, inCar);
                max = Vector3.Max(max, inCar);
            }
        }
        else
        {
            var at = body.InverseTransformPoint(shape.transform.position);
            min = at - new Vector3(0.25f, 0.7f, 0.1f);
            max = at + new Vector3(0.25f, 0f, 1f);
        }
        FindWheel(seat);
        float middle = (min.x + max.x) / 2f, high = max.y, back = min.z;
        if (seat.Wheel != null)
        {
            var rim = body.InverseTransformPoint(seat.Wheel.TransformPoint(seat.WheelCentre));
            float wheelHigh = rim.y + Tune["overWheel"], wheelBack = rim.z - Tune["behindWheel"];
            // the 360 and the unfinished K6 have no shape in the seat
            if (Mathf.Abs(rim.x - middle) > 0.15f || Mathf.Abs(wheelHigh - high) > 0.15f || Mathf.Abs(wheelBack - back) > 0.15f)
            {
                high = wheelHigh;
                back = wheelBack;
            }
            middle = rim.x;
        }
        if (passenger)
        {
            middle = -middle;
            seat.Wheel = null;
        }
        seat.TopAt = new Vector3(middle, high + Tune["headUp"], back + Tune["headForward"]);
        seat.HandsFallback = new Vector3(middle, high - 0.3f, back + 0.67f);

        Vector3 right = body.right, up = body.up, forward = body.forward;
        seat.Head = bones["head"];
        seat.Top = seat.Head.InverseTransformPoint(bones["head_end"].position + up * (Tune["hat"] * Tune["scale"]));
        var hips = bones["spine"];
        hips.rotation = Quaternion.AngleAxis(-Tune["recline"], right) * hips.rotation;
        seat.Head.rotation = Quaternion.AngleAxis(Tune["recline"] * Tune["nod"], right) * seat.Head.rotation;
        foreach (var (side, sign) in new[] { ("L", -1f), ("R", 1f) })
        {
            Aim(bones["thigh." + side], bones["shin." + side], Quaternion.AngleAxis(sign * Tune["splay"], up) * Quaternion.AngleAxis(-Tune["thigh"], right) * forward);
            Aim(bones["shin." + side], bones["foot." + side], Quaternion.AngleAxis(Tune["shin"], right) * forward);
            Aim(bones["foot." + side], bones["foot." + side + "_end"], Quaternion.AngleAxis(-Tune["foot"], right) * forward);
        }
        seat.Laps = new[] { bones["thigh.L"], bones["shin.L"], bones["thigh.R"], bones["shin.R"] };

        seat.Arms = new[] { ("L", -1f), ("R", 1f) }.Select(a => new Arm
        {
            Shoulder = bones["shoulder." + a.Item1],
            Upper = bones["upper_arm." + a.Item1],
            Fore = bones["forearm." + a.Item1],
            Palm = bones["palm.01." + a.Item1],
            UpperRest = bones["upper_arm." + a.Item1].localRotation,
            ForeRest = bones["forearm." + a.Item1].localRotation,
            PalmRest = bones["palm.01." + a.Item1].localRotation,
            Side = a.Item2,
        }).ToArray();
        foreach (var arm in seat.Arms)
        {
            var hand = new List<Transform>();
            for (var i = 0; i < arm.Fore.childCount; i++)
                hand.Add(arm.Fore.GetChild(i));
            arm.Hand = hand.Where(b => arm.Palm.IsChildOf(b) || b.name.StartsWith("palm") || b.name.StartsWith("hand")).ToArray();
            arm.HandRest = arm.Hand.Select(b => b.localRotation).ToArray();
            arm.Fingers = arm.Hand.SelectMany(b => b.GetComponentsInChildren<Transform>(true))
                .Where(b => b.name.StartsWith("f_") || b.name.StartsWith("thumb")).Where(b => !b.name.EndsWith("_end")).ToArray();
            arm.FingersRest = arm.Fingers.Select(b => b.localRotation).ToArray();
            // the characters stand with their arms out and the palms down
            arm.Facing = arm.Palm.InverseTransformDirection(Vector3.ProjectOnPlane(-model.transform.up, arm.Palm.up).normalized);
        }

        seat.Hidden = passenger ? Array.Empty<Renderer>() : shape.GetComponentsInChildren<Renderer>(true).Where(r => r.enabled).ToArray();
        foreach (var renderer in seat.Hidden)
            renderer.enabled = false;
        holder.SetActive(passenger || shape.activeSelf);
        _log.LogInfo($"Driver: crew {id.Crew} model {id.Index} {(passenger ? "rides" : "sits")} in {car.name}{(own ? ", mine" : "")}, wheel {(seat.Wheel != null ? $"{seat.Wheel.name} radius {seat.WheelRadius:F2}" : "not found")}");
        return seat;
    }

    private static void FindWheel(Seat seat)
    {
        var wheel = seat.Controller.SteeringWheel;
        var turned = wheel != null;
        if (wheel == null && seat.Car.SteeringWheel != null)
            wheel = seat.Car.SteeringWheel.transform;
        if (wheel == null)
            return;
        Vector3 min = new(float.MaxValue, float.MaxValue, float.MaxValue), max = -min;
        foreach (var filter in wheel.GetComponentsInChildren<MeshFilter>(true))
        {
            if (filter.sharedMesh == null)
                continue;
            var bounds = filter.sharedMesh.bounds;
            for (var corner = 0; corner < 8; corner++)
            {
                var at = bounds.center + Vector3.Scale(bounds.extents, new Vector3((corner & 1) * 2 - 1, (corner >> 1 & 1) * 2 - 1, (corner >> 2 & 1) * 2 - 1));
                var inWheel = wheel.InverseTransformPoint(filter.transform.TransformPoint(at));
                min = Vector3.Min(min, inWheel);
                max = Vector3.Max(max, inWheel);
            }
        }
        if (min.x > max.x)
            return;
        var size = max - min;
        var thin = size.x <= size.y && size.x <= size.z ? 0 : size.y <= size.z ? 1 : 2;
        var axis = turned ? (int)seat.Controller.steeringWheelRotateAround : thin;
        seat.WheelAxis = axis == 0 ? Vector3.right : axis == 1 ? Vector3.up : Vector3.forward;
        var across = axis == 0 ? Vector3.up : Vector3.right;
        var radius = (size.x + size.y + size.z - size[axis]) / 4f * wheel.TransformVector(across).magnitude;
        seat.WheelRadius = Mathf.Clamp(radius, 0.14f, 0.21f) * Tune["rim"];
        // the spokes reach back to the column, so the rim is at the driver's end of the wheel
        var middle = (min + max) / 2f;
        var scale = wheel.TransformVector(seat.WheelAxis).magnitude;
        var near = Vector3.Dot(wheel.TransformDirection(seat.WheelAxis), seat.Controller.transform.forward) > 0f ? -1f : 1f;
        seat.WheelCentre = middle + seat.WheelAxis * (near * Mathf.Max(0f, size[axis] / 2f - Tune["tube"] / scale));
        seat.Wheel = wheel;
    }

    // after the game has turned the wheel for this frame
    public static void Pose()
    {
        var camera = DrivingCamera.Current;
        var cockpit = camera != null && camera.IsCockpitView;
        var nth = 0;
        foreach (var seat in Seats.Values)
        {
            if (seat.Holder == null || seat.Shape == null || seat.Controller == null)
                continue;
            if (_view != null && nth++ == _viewOf && Eye() != null)
            {
                var eye = Eye().transform;
                if (_atWheel && seat.Wheel != null)
                {
                    var middle = seat.Wheel.TransformPoint(seat.WheelCentre);
                    eye.position = middle + seat.Controller.transform.TransformDirection(_view.Value);
                    eye.rotation = Quaternion.LookRotation(middle - eye.position, seat.Controller.transform.up);
                }
                else
                {
                    eye.position = seat.Controller.transform.TransformPoint(_view.Value);
                    eye.rotation = Quaternion.LookRotation(seat.Head.position - seat.Controller.transform.up * 0.25f - eye.position, seat.Controller.transform.up);
                }
            }
            // behind the wheel the player sees no body of their own, like in the game as it is
            var show = (seat.Passenger || seat.Shape.activeSelf) && !seat.Away && !(seat.Own && cockpit);
            if (seat.Holder.activeSelf != show)
                seat.Holder.SetActive(show);
            if (!show)
                continue;
            // something on the character moves it once it wakes up, so it is put back every frame
            seat.Model.position += seat.Controller.transform.TransformPoint(seat.TopAt + new Vector3(0f, 0f, seat.Lean)) - seat.Head.TransformPoint(seat.Top);
            try
            {
                Hands(seat);
            }
            catch (Exception e)
            {
                _log.LogWarning($"Driver: hands off the wheel in {seat.Car.name}: {e.Message}");
                seat.Arms = Array.Empty<Arm>();
            }
        }
    }

    private static void Hands(Seat seat)
    {
        var body = seat.Controller.transform;
        Vector3 right = body.right, up = body.up;
        var wheel = seat.Wheel;
        Vector3 centre = default, axis = default, top = default, across = default;
        var angle = 0f;
        if (wheel != null)
        {
            centre = wheel.TransformPoint(seat.WheelCentre);
            axis = wheel.TransformDirection(seat.WheelAxis).normalized;
            top = Vector3.ProjectOnPlane(up, axis).normalized;
            across = Vector3.Cross(axis, top);
            if (Vector3.Dot(across, right) < 0f)
                across = -across;
            if (wheel == seat.Controller.SteeringWheel)
                angle = Mathf.Clamp(seat.Controller.steeringWheelValue, -Tune["turn"], Tune["turn"]);
            if (!seat.Leaned)
                Lean(seat, centre, top, across);
        }
        foreach (var arm in seat.Arms)
        {
            arm.Upper.localRotation = arm.UpperRest;
            arm.Fore.localRotation = arm.ForeRest;
            arm.Palm.localRotation = arm.PalmRest;
            for (var i = 0; i < arm.Hand.Length; i++)
                arm.Hand[i].localRotation = arm.HandRest[i];
            for (var i = 0; i < arm.Fingers.Length; i++)
                arm.Fingers[i].localRotation = arm.FingersRest[i];
            Vector3 grip, outward = default;
            if (wheel != null)
            {
                var rest = Quaternion.AngleAxis(angle, axis) * Grip(seat, arm, top, across);
                grip = centre + rest;
                outward = rest.normalized;
            }
            else if (seat.Passenger)
            {
                var leg = arm.Side < 0f ? 0 : 2;
                grip = Vector3.Lerp(seat.Laps[leg].position, seat.Laps[leg + 1].position, Tune["lap"]) + up * Tune["lapUp"];
            }
            else
                grip = body.TransformPoint(seat.HandsFallback + new Vector3(arm.Side * 0.19f, 0f, 0f));
            var shoulder = arm.Upper.position;
            var wrist = grip + (shoulder - grip).normalized * Tune["reach"] + outward * Tune["palm"];
            float upper = (arm.Fore.position - shoulder).magnitude, fore = (arm.Palm.position - arm.Fore.position).magnitude;
            var to = wrist - shoulder;
            var reach = Mathf.Clamp(to.magnitude, Mathf.Abs(upper - fore) + 0.01f, upper + fore - 0.005f);
            var along = to.normalized;
            var near = (upper * upper - fore * fore + reach * reach) / (2f * reach);
            var bend = Mathf.Sqrt(Mathf.Max(0f, upper * upper - near * near));
            var out_ = Vector3.ProjectOnPlane(-up + right * (arm.Side * Tune["elbowOut"]), along).normalized;
            var elbow = shoulder + along * near + out_ * bend;
            Aim(arm.Upper, arm.Fore, elbow - shoulder);
            Aim(arm.Fore, arm.Palm, shoulder + along * reach - arm.Fore.position);
            if (wheel != null && arm.Hand.Length > 0)
                Close(arm, grip + outward * Tune["palm"], -outward);
        }
    }

    private static Vector3 Grip(Seat seat, Arm arm, Vector3 top, Vector3 across)
    {
        var hold = Tune["grip"] * Mathf.Deg2Rad;
        return (top * Mathf.Cos(hold) + across * (arm.Side * Mathf.Sin(hold))) * seat.WheelRadius;
    }

    private static void Lean(Seat seat, Vector3 centre, Vector3 top, Vector3 across)
    {
        seat.Leaned = true;
        var body = seat.Controller.transform;
        foreach (var arm in seat.Arms)
        {
            var rest = Grip(seat, arm, top, across);
            var wrist = centre + rest + rest.normalized * Tune["palm"];
            var length = (arm.Fore.position - arm.Upper.position).magnitude + (arm.Palm.position - arm.Fore.position).magnitude;
            float Short() => (wrist - arm.Upper.position).magnitude - Tune["reach"] - length * Tune["bend"];
            for (var turned = 0f; turned < Tune["shoulder"] && Short() > 0f; turned += 5f)
                arm.Shoulder.rotation = Quaternion.AngleAxis(-arm.Side * 5f, body.up) * arm.Shoulder.rotation;
            seat.Lean = Mathf.Max(seat.Lean, Mathf.Clamp(Short(), 0f, Tune["lean"]));
        }
        seat.Model.position += body.forward * seat.Lean;
    }

    private static void Close(Arm arm, Vector3 ahead, Vector3 inward)
    {
        var palm = arm.Palm;
        var along = (ahead - palm.position).normalized;
        var facing = Vector3.ProjectOnPlane(inward, along).normalized;
        var turn = Quaternion.LookRotation(along, facing) * Quaternion.Inverse(Quaternion.LookRotation(palm.up, palm.TransformDirection(arm.Facing)));
        foreach (var bone in arm.Hand)
            bone.rotation = turn * bone.rotation;
        foreach (var bone in arm.Fingers)
        {
            var hinge = Vector3.Cross(bone.up, facing);
            if (hinge.sqrMagnitude < 0.0001f)
                continue;
            bone.rotation = Quaternion.AngleAxis(Tune[bone.name.StartsWith("thumb") ? "thumb" : "curl"], hinge.normalized) * bone.rotation;
        }
    }

    private static void Aim(Transform bone, Transform child, Vector3 direction)
    {
        bone.rotation = Quaternion.FromToRotation(child.position - bone.position, direction) * bone.rotation;
    }

    private static void Drop(Seat seat)
    {
        if (seat.Holder != null)
            UnityEngine.Object.Destroy(seat.Holder);
        foreach (var renderer in seat.Hidden ?? Array.Empty<Renderer>())
            if (renderer != null)
                renderer.enabled = true;
    }

    private static Camera _eye;

    private static Camera Eye()
    {
        if (_eye == null)
            _eye = Camera.main != null ? Camera.main : Camera.allCameras.FirstOrDefault(c => c.name == "WorldCamera");
        return _eye;
    }

    public static string Test(string what)
    {
        var a = what.Split(':');
        if (a[0] == "tune" && a.Length == 3 && Tune.ContainsKey(a[1]))
        {
            Tune[a[1]] = float.Parse(a[2], CultureInfo.InvariantCulture);
            _tuned++;
            return "set, seats are built again";
        }
        if (a[0] == "on" && a.Length == 2)
        {
            Enabled.Value = a[1] == "1";
            return Enabled.Value ? "on" : "off";
        }
        var camera = DrivingCamera.Current;
        if (a[0] == "view" || a[0] == "wheel")
        {
            _atWheel = a[0] == "wheel";
            _viewOf = a.Length == 5 ? int.Parse(a[4]) : 0;
            _view = a.Length >= 4 ? (Vector3?)new Vector3(float.Parse(a[1], CultureInfo.InvariantCulture), float.Parse(a[2], CultureInfo.InvariantCulture), float.Parse(a[3], CultureInfo.InvariantCulture)) : null;
            var eye = Eye();
            if (camera != null)
                camera.enabled = _view == null;
            if (eye != null)
            {
                eye.gameObject.SetActive(true);
                eye.enabled = true;
            }
            if (_lamp == null && _view != null && Eye() != null)
            {
                _lamp = new GameObject("nrmp test lamp").AddComponent<Light>();
                _lamp.transform.SetParent(Eye().transform, false);
                _lamp.type = LightType.Point;
                _lamp.range = 6f;
                _lamp.intensity = 0.8f;
            }
            else if (_lamp != null && _view == null)
                UnityEngine.Object.Destroy(_lamp.gameObject);
            return _view != null ? $"held, {Eye()?.name}" : "let go";
        }
        if (a[0] == "cam" && a.Length == 2 && camera != null)
        {
            camera.ForceMode((DrivingCameraMode)int.Parse(a[1]));
            return camera.Mode.ToString();
        }
        return $"on {Enabled.Value}, on foot {_onFoot}, cockpit {(camera != null ? camera.IsCockpitView : (bool?)null)}, me {(_me != null ? $"{_me.Value.Crew}:{_me.Value.Index}" : "unknown")}, seats {Seats.Count}: " +
            string.Join("; ", Seats.Values.Select(s => s.Holder == null ? "gone" : $"{s.Car.name} {(s.Own ? "mine" : "theirs")} {s.Id.Crew}:{s.Id.Index} shown {s.Holder.activeInHierarchy} shape on {s.Shape.activeSelf} head {s.Head.position} wheel {(s.Wheel != null ? $"{s.Wheel.name} r {s.WheelRadius:F2} turned {(s.Wheel == s.Controller.SteeringWheel ? s.Controller.steeringWheelValue : 0f):F0}" : "none")}")) +
            " | tune: " + string.Join(", ", Tune.Select(t => $"{t.Key}={t.Value.ToString(CultureInfo.InvariantCulture)}"));
    }
}
#endif
