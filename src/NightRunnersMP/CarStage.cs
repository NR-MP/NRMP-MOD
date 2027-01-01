#if GAME_ONLINE
using System.Linq;
using BepInEx.Logging;
using PlanetJem.Rendering;
using PlanetJem.UI.Components;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace NightRunnersMP;

// the car on the cars page, filmed by a camera of its own far below the map. one car at a time, the last one goes before the next one loads
internal static class CarStage
{
    private const float Down = -3000f;
    private const int Pixels = 640;
    private const float SettleSeconds = 0.25f;
    private const float SpinDegrees = 12f;
    private const float StartTurn = 145f;
    private const float LookAfterSeconds = 4f;
    private const float WordSize = 0.75f;

    private static ManualLogSource _log;
    private static RemoteCars _cars;
    private static CarPicker _picker;
    private static Transform _room;
    private static Transform _table;
    private static RenderTexture _film;
    private static RawImage _glass;
    private static UIText _labels;
    private static UIText _values;
    private static UIText _hint;
    private static CarPicker.Row _told;
    private static string _line;
    private static Remote _order;
    private static GameObject _car;
    private static bool _taken;
    private static int _model;
    private static float _loadAt;
    private static float _lookAt;
    private static bool _looked;
    private static float _turn;
    // share of the screen: left, bottom, width, height
    private static Vector4 _spot = new(0.46f, 0.42f, 0.52f, 0.48f);
    private static Vector4 _facts = new(0.57f, 0.18f, 0.4f, 0.24f);
    private static Vector4 _under = new(0.5f, 0.05f, 0.47f, 0.12f);

    public static void Open(PageTable page, RemoteCars cars, CarPicker picker, ManualLogSource log)
    {
        Close();
        _log = log;
        _cars = cars;
        _picker = picker;
        var canvas = page.Canvas;
        var screen = canvas.GetComponent<RectTransform>().rect;
        _film = new RenderTexture(Mathf.RoundToInt(Pixels * screen.width * _spot.z / (screen.height * _spot.w)), Pixels, 24) { antiAliasing = 4 };

        _room = new GameObject("nrmp car stage").transform;
        _room.position = new Vector3(0f, Down, 0f);
        _table = new GameObject("turntable").transform;
        _table.SetParent(_room, false);
        var camera = new GameObject("camera").AddComponent<Camera>();
        camera.transform.SetParent(_room, false);
        camera.transform.localPosition = new Vector3(0f, 1.6f, -6.2f);
        camera.transform.localRotation = Quaternion.Euler(9f, 0f, 0f);
        camera.fieldOfView = 28f;
        camera.nearClipPlane = 0.1f;
        camera.farClipPlane = 20f;
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = Color.clear;
        camera.targetTexture = _film;
        Lamp(new Vector3(-3.5f, 3.6f, -4.5f), 22f);
        Lamp(new Vector3(4f, 2.4f, -3.5f), 12f);
        Lamp(new Vector3(0f, 4.2f, 3f), 10f);

        _glass = new GameObject("nrmp car glass") { layer = canvas.gameObject.layer }.AddComponent<RawImage>();
        _glass.texture = _film;
        _glass.raycastTarget = false;
        _glass.enabled = false;
        Place(_glass.rectTransform, canvas.transform, _spot);
        _labels = Words(page, _facts, HorizontalAlignmentOptions.Left);
        _labels.Color = page.Head;
        _values = Words(page, _facts, HorizontalAlignmentOptions.Right);
        _hint = Words(page, _under, HorizontalAlignmentOptions.Right);
        _turn = StartTurn;
    }

    public static void Close()
    {
        Drop();
        if (_glass != null)
            Object.Destroy(_glass.gameObject);
        foreach (var text in new[] { _labels, _values, _hint })
            if (text != null)
                Object.Destroy(text.gameObject);
        if (_room != null)
            Object.Destroy(_room.gameObject);
        if (_film != null)
        {
            _film.Release();
            Object.Destroy(_film);
        }
        _glass = null;
        _labels = _values = _hint = null;
        _told = null;
        _line = null;
        _room = null;
        _table = null;
        _film = null;
        _model = 0;
    }

    public static void Turn(float degrees) => _turn += degrees;

    public static void Show(CarPicker.Row row, string line)
    {
        if (_room == null)
            return;
        if (row.Model != _model)
        {
            _model = row.Model;
            _loadAt = Time.unscaledTime + SettleSeconds;
        }
        var failed = _cars.HasFailed(_model);
        if (_order?.Model != _model && Time.unscaledTime >= _loadAt)
        {
            Drop();
            Order(row);
        }
        if (_car == null && _order != null && !failed)
            _cars.Request(_order);
        var ready = _car != null && _order.Model == _model;
        _glass.enabled = ready;
        if (_car != null && !_looked && Time.unscaledTime >= _lookAt)
            Look();
        _turn += SpinDegrees * Time.unscaledDeltaTime;
        _table.localRotation = Quaternion.Euler(0f, _turn, 0f);
        Tell(row);
        Say(ready || _picker.Busy ? line : failed ? "No picture of this one" : "Loading");
    }

    // the car on the stage is a finished build, so adding it doesn't need a second one. once per build
    public static GameObject Take(int model)
    {
        if (_car == null || _taken || _order.Model != model)
            return null;
        _taken = true;
        return _car;
    }

    private static void Order(CarPicker.Row row)
    {
        var order = new Remote { Name = row.Name, TrueModel = row.Model, LocalPosition = _room.position };
        order.Built = car => Accept(order, car);
        _order = order;
    }

    private static void Accept(Remote order, GameObject car)
    {
        if (order != _order || _table == null)
        {
            Object.Destroy(car);
            return;
        }
        _car = car;
        _taken = false;
        car.SetActive(true);
        KeepDrawn(car);
        car.transform.SetParent(_table, false);
        car.transform.localRotation = Quaternion.identity;
        car.transform.localPosition = RemoteCars.TryBounds(car, out var bounds)
            ? new Vector3(-bounds.center.x, -bounds.min.y, -bounds.center.z)
            : Vector3.zero;
        _turn = StartTurn;
        _looked = false;
        _lookAt = Time.unscaledTime + LookAfterSeconds;
    }

    // the game stops drawing cars far from its own camera, and this one is kilometres away from it
    private static void KeepDrawn(GameObject car)
    {
        foreach (var detail in car.GetComponentsInChildren<CarDetail>(true))
        {
            detail.Release();
            detail.CabinAllowed = true;
            detail.enabled = false;
        }
    }

    private static void Look()
    {
        _looked = true;
        var drawn = 0;
        foreach (var renderer in _car.GetComponentsInChildren<Renderer>())
            if (renderer.enabled && !renderer.forceRenderingOff)
                drawn++;
        _log.LogInfo($"Cars page: {_car.name} on show, {drawn} parts drawn, {RemoteBuilds.Broken(_car)} without a mesh or paint");
    }

    private static void Drop()
    {
        if (_order != null)
            _order.Left = true;
        _order = null;
        if (_car != null && !_picker.Keep(_car))
            Object.Destroy(_car);
        _car = null;
    }

    private static void Say(string line)
    {
        if (line == _line)
            return;
        _line = line;
        _hint.SetText(line);
    }

    private static void Tell(CarPicker.Row row)
    {
        if (row == _told)
            return;
        _told = row;
        var room = _values.RectTransform.rect.width - _labels.LineWidth("Gearbox  ");
        _labels.SetText(string.Join("\n", row.Facts.Select(f => f.Label)));
        _values.SetText(string.Join("\n", row.Facts.Select(f => _values.Fit(f.Value, room))));
    }

    public static UIText Words(PageTable page, Vector4 spot, HorizontalAlignmentOptions side, RectTransform parent = null)
    {
        var text = page.Text();
        if (parent == null)
            parent = page.Canvas.GetComponent<RectTransform>();
        Place(text.RectTransform, parent, spot);
        text.RectTransform.localScale = Vector3.one * WordSize;
        text.RectTransform.pivot = Vector2.one * 0.5f;
        text.RectTransform.anchoredPosition = Vector2.zero;
        text.RectTransform.sizeDelta = new Vector2(parent.rect.width * spot.z, parent.rect.height * spot.w) * (1f / WordSize - 1f);
        text.HorizontalAlignment = side;
        text.VerticalAlignment = VerticalAlignmentOptions.Top;
        return text;
    }

    public static void Place(RectTransform rect, Transform parent, Vector4 spot)
    {
        rect.SetParent(parent, false);
        rect.anchorMin = new Vector2(spot.x, spot.y);
        rect.anchorMax = new Vector2(spot.x + spot.z, spot.y + spot.w);
        rect.offsetMin = rect.offsetMax = Vector2.zero;
    }

    private static void Lamp(Vector3 at, float strength)
    {
        var lamp = new GameObject("lamp").AddComponent<Light>();
        lamp.transform.SetParent(_room, false);
        lamp.transform.localPosition = at;
        lamp.type = LightType.Point;
        lamp.range = 14f;
        lamp.intensity = strength;
        lamp.shadows = LightShadows.None;
    }

    public static string State() =>
        _room == null ? "stage closed" : $"stage {_film.width}x{_film.height}, car {(_car == null ? "none" : _car.name)}, taken {_taken}, at {_table.position}, scale of time {Time.timeScale}";
}
#endif
