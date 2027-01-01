#if GAME_ONLINE
using System.Linq;
using PlanetJem.UI.Components;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace NightRunnersMP;

// the question over the cars page: boxes next to each other, or a list when they say something on the right
internal sealed class CarChoice
{
    private const float BoxWidth = 0.2f;
    private const float BoxGap = 0.03f;
    private const float Edge = 3f;
    private const float HeadHeight = 0.19f;
    private const float RowHeight = 0.07f;
    private const float RowGap = 0.012f;
    private const float ListHeight = 0.7f;
    private const float FullAlpha = 0.35f;
    private static readonly Vector4 Panel = new(0.2f, 0.34f, 0.6f, 0.34f);
    private static readonly Color Back = new(0.03f, 0.1f, 0.35f, 1f);
    private static readonly Color Picked = new(0.16f, 0.4f, 0.9f, 1f);

    private readonly GameObject _root;
    private readonly Image[] _fills;
    private readonly UIText[] _labels;
    private readonly UIText[] _notes;
    private readonly Option[] _options;
    private readonly Color _light;

    public CarChoice(PageTable page, string question, string note, Option[] options)
    {
        _light = page.Normal;
        _options = options;
        var list = options.Any(o => o.Note != null);
        var pitch = Mathf.Min(RowHeight + RowGap, ListHeight / options.Length);
        var panel = Panel;
        if (list)
        {
            panel.w = HeadHeight + options.Length * pitch + 0.02f;
            panel.y = 0.5f - panel.w / 2f;
        }
        var root = new GameObject("nrmp car choice") { layer = page.Canvas.gameObject.layer }.AddComponent<RectTransform>();
        _root = root.gameObject;
        CarStage.Place(root, page.Canvas.transform, new Vector4(0f, 0f, 1f, 1f));
        Box(root, panel);
        var line = new Vector4(panel.x + 0.02f, panel.y + panel.w - 0.11f, panel.z - 0.04f, 0.08f);
        Words(page, root, line, question);
        line.y -= 0.08f;
        Words(page, root, line, note);

        _fills = new Image[options.Length];
        _labels = new UIText[options.Length];
        _notes = new UIText[options.Length];
        var left = 0.5f - (options.Length * (BoxWidth + BoxGap) - BoxGap) / 2f;
        for (var i = 0; i < options.Length; i++)
        {
            var spot = list
                ? new Vector4(panel.x + 0.03f, panel.y + panel.w - HeadHeight - (i + 1) * pitch + RowGap, panel.z - 0.06f, pitch - RowGap)
                : new Vector4(left + i * (BoxWidth + BoxGap), panel.y + 0.03f, BoxWidth, 0.1f);
            _fills[i] = Box(root, spot);
            if (!list)
            {
                _labels[i] = Words(page, root, spot, options[i].Label);
                continue;
            }
            var name = new Vector4(spot.x + 0.015f, spot.y, 0.33f, spot.w);
            _labels[i] = Words(page, root, name, options[i].Label, HorizontalAlignmentOptions.Left);
            _notes[i] = Words(page, root, new Vector4(name.x + name.z, spot.y, spot.z - name.z - 0.03f, spot.w), options[i].Note ?? "", HorizontalAlignmentOptions.Right);
        }
    }

    public void Select(int at)
    {
        for (var i = 0; i < _fills.Length; i++)
        {
            _fills[i].color = i == at ? Picked : Back;
            var color = _light;
            if (!_options[i].Open)
                color.a = FullAlpha;
            _labels[i].Color = color;
            if (_notes[i] != null)
                _notes[i].Color = color;
        }
    }

    public void Close() => Object.Destroy(_root);

    private Image Box(RectTransform root, Vector4 spot)
    {
        Fill(root, spot, _light);
        var inside = Fill(root, spot, Back);
        inside.rectTransform.offsetMin = Vector2.one * Edge;
        inside.rectTransform.offsetMax = -Vector2.one * Edge;
        return inside;
    }

    private static Image Fill(RectTransform root, Vector4 spot, Color color)
    {
        var image = new GameObject("box") { layer = root.gameObject.layer }.AddComponent<Image>();
        image.color = color;
        image.raycastTarget = false;
        CarStage.Place(image.rectTransform, root, spot);
        return image;
    }

    private static UIText Words(PageTable page, RectTransform root, Vector4 spot, string line,
        HorizontalAlignmentOptions side = HorizontalAlignmentOptions.Center)
    {
        var text = CarStage.Words(page, spot, side, root);
        text.VerticalAlignment = VerticalAlignmentOptions.Middle;
        text.Color = page.Normal;
        text.SetText(text.Fit(line, text.RectTransform.rect.width));
        return text;
    }

    internal sealed record Option(string Label, string Note = null, bool Open = true);
}
#endif
