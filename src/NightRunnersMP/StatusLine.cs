using PlanetJem.UI.Overlay;
using TMPro;
using UnityEngine;

namespace NightRunnersMP;

// our status line is a copy of the game's version text, smaller, right under it
internal sealed class StatusLine
{
    private const float RescanEvery = 2f;
    private const float Scale = 0.7f;
    private const float Drop = 1.05f;

    private TMP_Text _text;
    private string _shown;
    private float _scanAt;

    public bool Shown => _text != null;

    public void Tick(string line)
    {
        if (Time.unscaledTime >= _scanAt && (_text == null || !_text.gameObject.activeInHierarchy) && line != null)
        {
            _scanAt = Time.unscaledTime + RescanEvery;
            Build();
        }
        if (_text == null)
            return;
        if (_text.gameObject.activeSelf != (line != null))
            _text.gameObject.SetActive(line != null);
        if (line == null || ReferenceEquals(line, _shown))
            return;
        _shown = line;
        _text.text = line;
    }

    private void Build()
    {
        TMP_Text source = null;
        foreach (var display in Object.FindObjectsOfType<UIVersionDisplay>(true))
        {
            var text = display.versionText_;
            if (text == null)
                continue;
            source = text;
            if (text.gameObject.activeInHierarchy)
                break;
        }
        if (source == null || (_text != null && _text.transform.parent == source.transform.parent))
            return;
        if (_text != null)
            Object.Destroy(_text.gameObject);

        var copy = Object.Instantiate(source.gameObject, source.transform.parent);
        copy.name = "NRMP status";
        // or its Start writes the game version over ours
        var own = copy.GetComponent<UIVersionDisplay>();
        if (own != null)
            Object.DestroyImmediate(own);
        _text = copy.GetComponent<TMP_Text>();
        _text.richText = false;
        _text.textWrappingMode = TextWrappingModes.NoWrap;
        _text.overflowMode = TextOverflowModes.Overflow;
        _text.enableAutoSizing = false;
        _text.fontSize = source.fontSize * Scale;
        _text.rectTransform.anchoredPosition -= new Vector2(0f, source.fontSize * Drop);
        _shown = null;
    }
}
