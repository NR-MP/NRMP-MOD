#if GAME_ONLINE
using System;
using PlanetJem.Walk;
using UnityEngine;
using UnityEngine.UI;

namespace NightRunnersMP;

// the figure on the wardrobe page, filmed by a camera of its own far below the map
internal static class Mirror
{
    private const float Down = -3000f;
    private const float Tall = 1.8f;
    private const int Pixels = 512;
    private const string IdleClip = "A_Idle_Standing_Masc";

    private static Transform _room;
    private static Camera _camera;
    private static RenderTexture _film;
    private static RawImage _glass;
    private static Transform _figure;
    private static AvatarModelId _id;
    private static float _turn;
    // share of the screen: left, bottom, width, height
    private static Vector4 _spot = new(0.62f, 0.12f, 0.36f, 0.68f);

    public static void Open(Canvas canvas)
    {
        Close();
        var screen = canvas.GetComponent<RectTransform>().rect;
        var size = new Vector2(screen.width * _spot.z, screen.height * _spot.w);
        _film = new RenderTexture(Mathf.RoundToInt(Pixels * size.x / size.y), Pixels, 24) { antiAliasing = 4 };

        _room = new GameObject("nrmp mirror").transform;
        _room.position = new Vector3(0f, Down, 0f);
        _camera = new GameObject("camera").AddComponent<Camera>();
        _camera.transform.SetParent(_room, false);
        _camera.transform.localPosition = new Vector3(0f, Tall * 0.52f, -4f);
        _camera.fieldOfView = 28f;
        _camera.nearClipPlane = 0.1f;
        _camera.farClipPlane = 10f;
        _camera.clearFlags = CameraClearFlags.SolidColor;
        _camera.backgroundColor = Color.clear;
        _camera.targetTexture = _film;
        Lamp(new Vector3(-1.5f, 2.4f, -2.2f), 5f);
        Lamp(new Vector3(1.8f, 1.2f, -1.8f), 2.5f);

        var glass = new GameObject("nrmp mirror glass") { layer = canvas.gameObject.layer };
        var rect = glass.AddComponent<RectTransform>();
        rect.SetParent(canvas.transform, false);
        rect.anchorMin = new Vector2(_spot.x, _spot.y);
        rect.anchorMax = new Vector2(_spot.x + _spot.z, _spot.y + _spot.w);
        rect.offsetMin = rect.offsetMax = Vector2.zero;
        _glass = glass.AddComponent<RawImage>();
        _glass.texture = _film;
        _glass.raycastTarget = false;
        _turn = 180f;
    }

    public static void Close()
    {
        if (_glass != null)
            UnityEngine.Object.Destroy(_glass.gameObject);
        if (_room != null)
            UnityEngine.Object.Destroy(_room.gameObject);
        if (_film != null)
        {
            _film.Release();
            UnityEngine.Object.Destroy(_film);
        }
        _glass = null;
        _room = null;
        _camera = null;
        _film = null;
        _figure = null;
    }

    public static void Turn(float degrees) => _turn += degrees;

    public static void Show(AvatarModelId id, byte[] outfit)
    {
        if (_room == null)
            return;
        if (_figure == null || _id.Crew != id.Crew || _id.Index != id.Index)
        {
            var prefab = Wardrobe.Prefab(id.Crew, id.Index);
            if (prefab == null)
                return;
            if (_figure != null)
                UnityEngine.Object.Destroy(_figure.gameObject);
            _figure = Build(prefab);
            _id = id;
        }
        var animator = _figure.GetComponentInChildren<Animator>();
        var idle = Poses.Clip(IdleClip);
        if (animator != null && idle != null)
            idle.SampleAnimation(animator.gameObject, Time.unscaledTime % Mathf.Max(idle.length, 0.01f));
        _figure.localPosition = Vector3.zero;
        _figure.localRotation = Quaternion.Euler(0f, _turn, 0f);
        Wardrobe.Dress(null, _figure, id, outfit);
    }

    private static Transform Build(GameObject prefab)
    {
        var holder = new GameObject("figure");
        holder.SetActive(false);
        holder.transform.SetParent(_room, false);
        var figure = UnityEngine.Object.Instantiate(prefab, holder.transform, false).transform;
        foreach (var collider in figure.GetComponentsInChildren<Collider>(true))
            UnityEngine.Object.DestroyImmediate(collider);
        foreach (var rigid in figure.GetComponentsInChildren<Rigidbody>(true))
            UnityEngine.Object.DestroyImmediate(rigid);
        foreach (var behaviour in figure.GetComponentsInChildren<Behaviour>(true))
            behaviour.enabled = false;
        foreach (var child in figure.GetComponentsInChildren<Transform>(true))
            if (child.GetComponent<MeshRenderer>() != null || child.name == "Blob_Shadow")
                child.gameObject.SetActive(false);
        foreach (var skin in figure.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            skin.updateWhenOffscreen = true;
        foreach (var animator in figure.GetComponentsInChildren<Animator>(true))
        {
            // the idle clip is played by hand, the character's own controller leaves it in a T-pose here
            animator.runtimeAnimatorController = null;
            animator.enabled = true;
        }
        holder.SetActive(true);
        // no holder in between, so throwing the figure away takes everything with it
        figure.SetParent(_room, false);
        UnityEngine.Object.Destroy(holder);
        return figure;
    }

    private static void Lamp(Vector3 at, float strength)
    {
        var lamp = new GameObject("lamp").AddComponent<Light>();
        lamp.transform.SetParent(_room, false);
        lamp.transform.localPosition = at;
        lamp.type = LightType.Point;
        lamp.range = 8f;
        lamp.intensity = strength;
        lamp.shadows = LightShadows.None;
    }

    public static string State() =>
        _room == null ? "mirror closed" : $"mirror {_film.width}x{_film.height}, figure {(_figure == null ? "none" : $"{_figure.name} {_id.Crew}:{_id.Index} height {_figure.GetComponentInChildren<SkinnedMeshRenderer>(true)?.bounds.size.y}")}, glass {_glass.rectTransform.rect}";
}
#endif
