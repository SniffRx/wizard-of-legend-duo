using System;
using UnityEngine;

namespace WolMultiplayer.UI
{
    internal static class DuoTheme
    {
        internal static readonly Color Ground = Hex(0x17121F), Panel = Hex(0x241C2E), Raised = Hex(0x30253C);
        internal static readonly Color Line = Hex(0x58445E), Ink = Hex(0xF5E9D5), Muted = Hex(0xC5B6CE);
        internal static readonly Color ControlLine = Hex(0x927D9C);
        internal static readonly Color Gold = Hex(0xE9C580), Amber = Hex(0xEDB778), Mint = Hex(0x96D4C0), Error = Hex(0xF1A992);
        private static GUIStyle? _title, _heading, _body, _small, _button, _code;
        private static Font? _font;
        private static float _fontRetry;
        private static Matrix4x4 _matrix;
        internal static float Width, Height;
        private static Color Hex(int rgb) { return new Color(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, 1); }

        private static void Styles()
        {
            if (_font == null && Time.realtimeSinceStartup >= _fontRetry)
            {
                _fontRetry = Time.realtimeSinceStartup + 1;
                try { _font = ChaosBundle.Get<Font>("Assets/Fonts/MunroSmall.ttf"); if (_font != null) _body = null; } catch { }
            }
            if (_body != null) return;
            _title = Style(34, Ink); _heading = Style(23, Ink); _body = Style(18, Ink);
            _small = Style(14, Muted); _button = Style(16, Ink); _code = Style(20, Ink);
        }
        private static GUIStyle Style(int size, Color color)
        {
            // MunroSmall's visible bitmap letters occupy roughly half the em box.
            var style = new GUIStyle(GUI.skin.label) { font = _font, fontSize = _font != null ? Mathf.RoundToInt(size * (size <= 14 ? 1.8f : 1.6f)) : size, alignment = TextAnchor.MiddleLeft,
                clipping = TextClipping.Clip, padding = new RectOffset(0, 0, 0, 0), wordWrap = false };
            style.normal.textColor = color;
            return style;
        }
        internal static void Fill(Rect rect, Color color)
        {
            Color old = GUI.color; GUI.color = color; GUI.DrawTexture(rect, Texture2D.whiteTexture); GUI.color = old;
        }
        internal static void Frame(Rect rect, Color fill, Color border, float thickness = 2)
        {
            Fill(rect, border); Fill(new Rect(rect.x + thickness, rect.y + thickness, rect.width - thickness * 2, rect.height - thickness * 2), fill);
        }
        internal static void Label(Rect rect, string text, int size = 18, Color? color = null, bool wrap = false)
        {
            Styles(); GUIStyle style = size >= 30 ? _title! : size >= 22 ? _heading! : size >= 18 ? _body! : _small!;
            Color old = style.normal.textColor; bool oldWrap = style.wordWrap;
            style.normal.textColor = color ?? Ink; style.wordWrap = wrap;
            GUI.Label(rect, text, style);
            style.normal.textColor = old; style.wordWrap = oldWrap;
        }
        internal static void Code(Rect rect, string text)
        {
            Styles(); GUI.Label(rect, text, _code!);
        }
        internal static bool Button(Rect rect, string label, bool selected = false, bool enabled = true, bool primary = false)
        {
            selected = selected && enabled;
            Styles(); bool hover = enabled && rect.Contains(Event.current.mousePosition);
            Color background = primary ? Gold : hover || selected ? Raised : Panel;
            Color border = enabled && (selected || hover || primary) ? Gold : ControlLine;
            if (!enabled) { background = Panel; border = Line; }
            Frame(rect, background, border, selected ? 3 : 2);
            if (selected) Fill(new Rect(rect.x + 7, rect.center.y - 3, 6, 6), primary ? Ground : Gold);
            _button!.normal.textColor = !enabled ? Muted : primary ? Ground : Ink;
            _button.alignment = TextAnchor.MiddleCenter;
            GUI.Label(new Rect(rect.x + 6, rect.y, rect.width - 12, rect.height), label, _button);
            bool old = GUI.enabled; GUI.enabled = old && enabled;
            bool pressed = GUI.Button(rect, GUIContent.none, GUIStyle.none);
            GUI.enabled = old;
            return pressed;
        }
        internal static void Status(Rect rect, string text, Color color)
        {
            Fill(new Rect(rect.x, rect.center.y - 3, 6, 6), color);
            Label(new Rect(rect.x + 16, rect.y, rect.width - 16, rect.height), text, 14, color);
        }
        internal static void Begin(string title, string subtitle, float requestedHeight = 620)
        {
            Styles(); _matrix = GUI.matrix;
            float scale = Mathf.Clamp(Screen.height / 800f, 0.75f, 1.25f);
            float viewW = Screen.width / scale, viewH = Screen.height / scale;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1));
            Fill(new Rect(0, 0, viewW, viewH), new Color(0.04f, 0.025f, 0.07f, 0.92f));
            Width = Mathf.Min(1080, viewW - 40); Height = Mathf.Min(requestedHeight, viewH - 32);
            var rect = new Rect((viewW - Width) / 2, (viewH - Height) / 2, Width, Height);
            for (int i = 4; i > 0; i--) Fill(new Rect(rect.x - i, rect.y + 8 - i, rect.width + i * 2, rect.height + i * 2), new Color(0, 0, 0, 0.055f));
            Frame(rect, Ground, Line, 2);
            Fill(new Rect(rect.x + 2, rect.y + 2, rect.width - 4, 3), Gold);
            GUI.BeginGroup(rect);
            Label(new Rect(32, 23, Width - 180, 46), title, 34);
            Label(new Rect(34, 73, Width - 68, 34), subtitle, 18, Muted);
            Fill(new Rect(34, 121, Width - 68, 1), Line);
        }
        internal static void End()
        {
            GUI.EndGroup(); GUI.matrix = _matrix;
        }
        internal static void Hint(Rect rect, string key, string meaning)
        {
            Styles(); float cap = Mathf.Max(30, _small!.CalcSize(new GUIContent(key)).x + 16);
            Frame(new Rect(rect.x, rect.y + 3, cap, rect.height - 6), Raised, Line);
            Label(new Rect(rect.x + 8, rect.y, cap - 8, rect.height), key, 14, Ink);
            Label(new Rect(rect.x + cap + 10, rect.y, rect.width - cap - 10, rect.height), meaning, 14, Muted);
        }
    }
}
