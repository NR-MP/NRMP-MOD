using System;
using System.Collections.Generic;
using BepInEx.Logging;
using NightRunnersMP.Shared;
using Rewired;
using UnityEngine;

namespace NightRunnersMP;

// samp chat: lines top left, coloured names, T to type. game keys off while typing so you can't drive into a wall
internal sealed class ChatBox
{
    private const KeyCode TypeKey = KeyCode.T;
    private const int MaxLines = 100;
    private const int LinesShown = 10;
    private const int WrapAt = 90;
    private const float DesignHeight = 1080f;
    private const float Left = 16f;
    private const float Top = 44f;
    private const float RowHeight = 24f;
    private const float PictureSize = 20f;
    private const float InputWidth = 760f;
    private const float InputHeight = 30f;
    private const int FontSize = 19;
    // quiet this long and the lines fade out, a new line or T brings them back
    private const float ShowSeconds = 12f;
    private const float FadeSeconds = 2f;

    private static readonly Color NoticeColor = new(1f, 0.85f, 0.4f);
    private static readonly Color CrewColor = new(0.45f, 1f, 0.55f);
    private static readonly Color Shadow = new(0f, 0f, 0f, 0.9f);
    // the game's own two reds for staff, so no player name is red
    public static readonly Color AdminColor = new(1f, 0.15f, 0.15f);
    public static readonly Color ModeratorColor = new(1f, 0.42f, 0.4f);
    private static readonly Color[] Names =
    {
        new(0.8f, 0.85f, 1f), new(0.4f, 0.7f, 1f), new(0.45f, 1f, 0.45f), new(1f, 0.8f, 0.3f),
        new(1f, 0.5f, 1f), new(0.35f, 1f, 1f), new(1f, 0.6f, 0.25f), new(0.75f, 0.6f, 1f),
    };

    // the number is what's saved and sent, so new ones only go at the end
    public static readonly (string Name, Color Color)[] Picks =
    {
        ("Auto", default), ("Silver", Names[0]), ("Blue", Names[1]), ("Cyan", Names[5]), ("Mint", new(0.55f, 1f, 0.8f)), ("Green", Names[2]),
        ("Lime", new(0.75f, 1f, 0.3f)), ("Yellow", new(1f, 1f, 0.4f)), ("Gold", Names[3]), ("Orange", Names[6]), ("Pink", new(1f, 0.7f, 0.9f)),
        ("Magenta", Names[4]), ("Purple", Names[7]),
    };

    public static int Picked;

    private readonly ManualLogSource _log;
    private readonly Action<string> _send;
    private readonly List<Line> _lines = new();
    private GUIStyle _style;
    private Texture2D _inputBack;
    private string _draft = "";
    private int _scroll;
    private bool _skipLetter;
    private float _shownAt = -ShowSeconds - FadeSeconds;
    private float _alpha = 1f;

    public bool IsTyping { get; private set; }
    // hide UI is on, T still opens the box
    public bool Muted { get; set; }

    public ChatBox(ManualLogSource log, Action<string> send)
    {
        _log = log;
        _send = send;
    }

    // on 3.4.6 the game's own chat window can show the lines and take the typing instead
    public static Func<bool> GameChat;
    // the chat switch in the game's own settings
    public static Func<bool> Off;
    public Func<int, Staff> StaffOf;
    public Func<string, Color?> CrewColour;
    public Func<int, int> PickOf;
    public static Action<long, string, string, bool> GameLine;
    public static Action<long> GameHide;
    public Func<int> Me;

    public void Add(string from, string crew, int slot, Texture2D picture, bool hasPicture, string text) =>
        AddLine(from, NameColor(slot), picture, hasPicture, text, 0, slot == Me?.Invoke(), crew);

    public Color NameColor(int slot) => NameColor(slot, StaffOf?.Invoke(slot) ?? Staff.None, PickOf?.Invoke(slot) ?? 0);

    private static Color NameColor(int slot, Staff staff, int pick) => staff switch
    {
        Staff.Admin => AdminColor,
        Staff.Moderator => ModeratorColor,
        _ => pick > 0 && pick < Picks.Length ? Picks[pick].Color : Names[slot % Names.Length],
    };

    public void AddCrew(string from, Texture2D picture, bool hasPicture, string text) =>
        AddLine($"(CREW) {from}", CrewColor, picture, hasPicture, text);

    public void AddNotice(string text) => AddLine("", NoticeColor, null, false, text);

    // a line the server numbered, so a moderator can take it down later
    public void AddSaid(long id, string from, string crew, int slot, Texture2D picture, bool hasPicture, string text) =>
        AddLine(from, NameColor(slot), picture, hasPicture, text, id, slot == Me?.Invoke(), crew);

    public void AddPast(long id, string from, string crew, int slot, Staff staff, int pick, Texture2D picture, bool hasPicture, string text) =>
        AddLine(from, NameColor(slot, staff, pick), picture, hasPicture, text, id, false, crew);

    public void Hide(long id)
    {
        GameHide?.Invoke(id);
        var first = true;
        foreach (var line in _lines)
        {
            if (line.Id != id)
                continue;
            line.Text = first ? "(taken down by a moderator)" : "";
            first = false;
        }
    }

    private void AddLine(string from, Color color, Texture2D picture, bool hasPicture, string text, long id = 0, bool own = false, string crew = "")
    {
        _log.LogInfo(from.Length > 0 ? $"Chat {from}: {text}" : $"Chat {text}");
        GameLine?.Invoke(id, from, text, own);
        var first = true;
        foreach (var part in Wrap(text))
        {
            _lines.Add(new Line
            {
                From = first ? from : "",
                Crew = crew,
                // wrapped lines have no name, so they'd get drawn in the name colour. only notices keep theirs
                Color = first || from.Length == 0 ? color : Color.white,
                Picture = first ? picture : null,
                HasPicture = hasPicture,
                Text = part,
                Id = id,
            });
            first = false;
        }
        if (_lines.Count > MaxLines)
            _lines.RemoveRange(0, _lines.Count - MaxLines);
        _scroll = 0;
        _shownAt = Time.unscaledTime;
    }

    private static IEnumerable<string> Wrap(string text)
    {
        while (text.Length > WrapAt)
        {
            var cut = text.LastIndexOf(' ', WrapAt);
            if (cut <= 0)
                cut = WrapAt;
            yield return text.Substring(0, cut);
            text = text.Substring(cut).TrimStart();
        }
        yield return text;
    }

    public void Draw(bool connected, bool blocked)
    {
        if (!connected)
        {
            if (IsTyping)
                SetTyping(false);
            return;
        }
        if (GameChat?.Invoke() == true || Off?.Invoke() == true)
        {
            if (IsTyping)
                SetTyping(false);
            return;
        }
        var e = Event.current;
        if (IsTyping && _skipLetter && e.type == EventType.KeyUp && e.keyCode == TypeKey)
            _skipLetter = false;
        if (IsTyping && e.type == EventType.KeyDown)
        {
            HandleKey(e);
            e.Use();
        }
        else if (!IsTyping && !blocked && e.type == EventType.KeyDown && e.keyCode == TypeKey)
        {
            SetTyping(true);
            _skipLetter = true;
            e.Use();
        }
        if (e.type != EventType.Repaint)
            return;
        if (IsTyping)
            _shownAt = Time.unscaledTime;
        _alpha = Mathf.Clamp01(1f - (Time.unscaledTime - _shownAt - ShowSeconds) / FadeSeconds);
        if (_alpha <= 0f || (Muted && !IsTyping))
            return;

        var scale = Screen.height / DesignHeight;
        if (_style == null || _style.font != Avatars.TagFont)
            _style = new GUIStyle { font = Avatars.TagFont, fontSize = Mathf.RoundToInt(FontSize * scale), clipping = TextClipping.Overflow };
        _style.normal.textColor = Color.white;

        var last = _lines.Count - _scroll;
        var first = Math.Max(0, last - LinesShown);
        for (var i = first; i < last; i++)
            DrawLine(_lines[i], Left * scale, (Top + (i - first) * RowHeight) * scale, scale);
        if (IsTyping)
            DrawInput(scale);
    }

    private void DrawLine(Line line, float x, float y, float scale)
    {
        if (line.Picture != null)
        {
            var saved = GUI.color;
            GUI.color = Faded(Color.white);
            Hud.Texture(new Rect(x, y, PictureSize * scale, PictureSize * scale), line.Picture);
            GUI.color = saved;
            x += (PictureSize + 6f) * scale;
        }
        if (line.From.Length == 0)
        {
            Text(x, y, line.Text, line.Color);
            return;
        }
        var name = $"{line.From}: ";
        Text(x, y, name, line.Color);
        if (line.Crew.Length > 0 && CrewColour?.Invoke(line.Crew) is Color crew)
        {
            // through the style like the name tags, GUI.color comes out darker
            _style.normal.textColor = crew;
            var saved = GUI.color;
            GUI.color = Faded(Color.white);
            var tag = new GUIContent($"[{line.Crew}]");
            var size = _style.CalcSize(tag);
            GUI.Label(new Rect(x, y, size.x, size.y), tag, _style);
            GUI.color = saved;
            _style.normal.textColor = Color.white;
        }
        Text(x + _style.CalcSize(new GUIContent(name)).x, y, line.Text, Color.white);
    }

    private void DrawInput(float scale)
    {
        var y = (Top + LinesShown * RowHeight + 8f) * scale;
        if (_inputBack == null)
        {
            _inputBack = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            _inputBack.SetPixel(0, 0, new Color(0f, 0f, 0f, 0.6f));
            _inputBack.Apply();
        }
        Hud.Texture(new Rect(Left * scale, y, InputWidth * scale, InputHeight * scale), _inputBack);
        Text((Left + 8f) * scale, y + 3f * scale, $"Say: {_draft}_", Color.white);
    }

    private void Text(float x, float y, string text, Color color)
    {
        var size = _style.CalcSize(new GUIContent(text));
        var saved = GUI.color;
        GUI.color = Faded(Shadow);
        GUI.Label(new Rect(x + 1, y + 1, size.x, size.y), text, _style);
        GUI.Label(new Rect(x - 1, y - 1, size.x, size.y), text, _style);
        GUI.color = Faded(color);
        GUI.Label(new Rect(x, y, size.x, size.y), text, _style);
        GUI.color = saved;
    }

    private Color Faded(Color color) => new(color.r, color.g, color.b, color.a * _alpha);

    private void HandleKey(Event e)
    {
        if (_skipLetter)
        {
            if (e.keyCode == KeyCode.None || e.keyCode == TypeKey)
                return;
            _skipLetter = false;
        }

        switch (e.keyCode)
        {
            case KeyCode.Return:
            case KeyCode.KeypadEnter:
                if (_draft.Trim().Length > 0)
                    _send(_draft.Trim());
                SetTyping(false);
                break;
            case KeyCode.Escape:
                EscGuard.Hold();
                SetTyping(false);
                break;
            case KeyCode.PageUp:
                _scroll = Math.Min(_scroll + LinesShown / 2, Math.Max(0, _lines.Count - LinesShown));
                break;
            case KeyCode.PageDown:
                _scroll = Math.Max(0, _scroll - LinesShown / 2);
                break;
            case KeyCode.Backspace:
                if (_draft.Length > 0)
                    _draft = _draft.Substring(0, _draft.Length - 1);
                break;
            default:
                if (!char.IsControl(e.character) && _draft.Length < Protocol.MaxChatLength)
                    _draft += e.character;
                break;
        }
    }

    private void SetTyping(bool typing)
    {
        IsTyping = typing;
        if (!typing)
            _skipLetter = false;
        _draft = "";
        _scroll = 0;
        if (ReInput.isReady && (typing || !EscGuard.Holding))
            ReInput.controllers.Keyboard.enabled = !typing;
    }

    private sealed class Line
    {
        public string From;
        public string Crew;
        public Color Color;
        public Texture2D Picture;
        public bool HasPicture;
        public string Text;
        public long Id;
    }
}
