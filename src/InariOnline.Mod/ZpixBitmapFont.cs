using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace InariOnline.Mod
{
    /// <summary>Zpix 位图与系统字体共用颜色标记，按整段文本选择绘制方式。</summary>
    public sealed class ZpixBitmapFont : IDisposable
    {
        public const int Cell = 16;
        public const int GlyphHeight = 12;
        public string Status { get; private set; }
        public bool Ready => _atlas != null;

        internal string DescribeForUi()
        {
            if (!_preferBitmap) return Localization.T("diag.font.system");
            return Ready ? Localization.T("diag.font.bitmap", _glyphs.Count, _atlas.width, _atlas.height)
                : Localization.T("diag.font.fallback");
        }

        private struct Glyph
        {
            public byte Advance;
            public ushort Col;
            public ushort Row;
        }

        private struct Token
        {
            public Glyph Glyph;
            public Color Color;
            public bool IsBreak;
            public bool IsSpace;
        }

        private static readonly char[] LineBreaks = { '\n', '\r' };
        private static readonly Func<Font, int, bool> HasSupplementaryGlyph = BindSupplementaryGlyphCheck();
        private readonly Dictionary<int, Glyph> _glyphs = new Dictionary<int, Glyph>(8192);
        private readonly Dictionary<int, bool> _systemGlyphs = new Dictionary<int, bool>();
        private Texture2D _atlas;
        private string _locale;
        private bool _preferBitmap;
        private Font _dynamicFont;
        private GUIStyle _systemStyle;

        public static ZpixBitmapFont Load()
        {
            var font = new ZpixBitmapFont();
            font.LoadAtlas();
            font.ApplyLanguage(Localization.CurrentLocale);
            return font;
        }

        private void LoadAtlas()
        {
            Texture2D texture = null;
            try
            {
                string dir = Path.GetDirectoryName(typeof(ZpixBitmapFont).Assembly.Location) ?? ".";
                string png = Path.Combine(dir, "zpix-atlas.png");
                string tsv = Path.Combine(dir, "zpix-atlas.tsv");
                if (!File.Exists(png) || !File.Exists(tsv))
                {
                    Status = "缺少 Zpix 位图图集，回退系统字体";
                    return;
                }

                texture = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                if (!ImageConversion.LoadImage(texture, File.ReadAllBytes(png), false))
                    throw new InvalidDataException("zpix-atlas.png 解码失败");
                texture.filterMode = FilterMode.Point;
                texture.wrapMode = TextureWrapMode.Clamp;
                foreach (string row in File.ReadLines(tsv))
                {
                    if (row.Length == 0 || row[0] == '#') continue;
                    var parts = row.Split('\t');
                    int codePoint = int.Parse(parts[0], CultureInfo.InvariantCulture);
                    int advance = int.Parse(parts[1], CultureInfo.InvariantCulture);
                    ushort col = ushort.Parse(parts[2], CultureInfo.InvariantCulture);
                    ushort line = ushort.Parse(parts[3], CultureInfo.InvariantCulture);
                    if (advance < 0 || advance > Cell || (col + 1) * Cell > texture.width || (line + 1) * Cell > texture.height)
                        throw new InvalidDataException("Zpix 字形超出图集范围");
                    _glyphs[codePoint] = new Glyph { Advance = (byte)advance, Col = col, Row = line };
                }
                if (_glyphs.Count == 0) throw new InvalidDataException("zpix-atlas.tsv 为空");
                _atlas = texture;
                Status = $"Zpix 位图字体已加载（{_glyphs.Count} 字形，{texture.width}x{texture.height}）";
            }
            catch (Exception ex)
            {
                _glyphs.Clear();
                Status = "Zpix 位图字体加载失败，回退系统字体：" + ex.Message;
            }
            finally
            {
                if (_atlas == null && texture != null) UnityEngine.Object.Destroy(texture);
            }
        }

        internal void ApplyLanguage(string locale)
        {
            if (string.Equals(_locale, locale, StringComparison.OrdinalIgnoreCase)) return;
            _locale = locale;
            _preferBitmap = FontPolicy.PrefersBitmap(locale);
            ClearSystemFont();
        }

        private void ClearSystemFont()
        {
            _systemStyle = null;
            _systemGlyphs.Clear();
            if (_dynamicFont != null) UnityEngine.Object.Destroy(_dynamicFont);
            _dynamicFont = null;
        }

        public void Dispose()
        {
            ClearSystemFont();
            if (_atlas != null) UnityEngine.Object.Destroy(_atlas);
            _atlas = null;
        }

        public int LineHeight(int scale)
        {
            int height = Cell * scale;
            if (_preferBitmap && Ready) return height;
            return Mathf.Max(height, Mathf.CeilToInt(GetSystemStyle(scale, wrap: false).lineHeight));
        }

        public float MeasureHeight(string text, int scale, float maxWidth)
        {
            var tokens = BitmapTokens(text, Color.white);
            if (tokens == null) return LayoutSystem(text, scale, maxWidth).Size.y;
            int count = 0;
            foreach (var _ in BitmapLines(tokens, scale, maxWidth)) count++;
            return count * Cell * scale;
        }

        public float MeasureWidth(string text, int scale)
        {
            var tokens = BitmapTokens(text, Color.white);
            if (tokens == null) return LayoutSystem(text, scale, 0f).Size.x;
            float width = 0f;
            foreach (var line in BitmapLines(tokens, scale, 0f)) width = Mathf.Max(width, line.Width);
            return width;
        }

        public float DrawWrapped(float x, float y, string text, int scale, float maxWidth, Color baseColor)
        {
            var tokens = BitmapTokens(text, baseColor);
            if (tokens == null)
            {
                var (content, size) = LayoutSystem(text, scale, maxWidth);
                DrawSystem(x, y, size, content, baseColor);
                return size.y;
            }

            float cy = Mathf.Round(y);
            float startY = cy;
            foreach (var line in BitmapLines(tokens, scale, maxWidth))
            {
                DrawBitmap(x, cy, tokens, line.Start, line.Count, scale);
                cy += Cell * scale;
            }
            return cy - startY;
        }

        public float DrawSingle(float x, float y, string text, int scale, Color baseColor, float maxWidth)
        {
            int end = text?.IndexOfAny(LineBreaks) ?? -1;
            if (end >= 0) text = text.Substring(0, end);
            var tokens = BitmapTokens(text, baseColor);
            if (tokens == null)
            {
                var (content, size) = LayoutSystem(text, scale, 0f);
                if (maxWidth > 0f) size.x = Mathf.Min(size.x, maxWidth);
                DrawSystem(x, y, size, content, baseColor);
                return size.x;
            }

            foreach (var line in BitmapLines(tokens, scale, maxWidth, single: true))
            {
                DrawBitmap(x, y, tokens, line.Start, line.Count, scale);
                return line.Width;
            }
            return 0f;
        }

        private static bool TryColorTag(string text, int i, out int end, out Color? color)
        {
            color = null;
            end = text.IndexOf('>', i + 1);
            if (end < 0) return false;
            string tag = text.Substring(i + 1, end - i - 1);
            if (string.Equals(tag, "/color", StringComparison.OrdinalIgnoreCase)) return true;
            if (!tag.StartsWith("color=", StringComparison.OrdinalIgnoreCase) ||
                !ColorUtility.TryParseHtmlString("#" + tag.Substring(6).TrimStart('#'), out var parsed)) return false;
            color = parsed;
            return true;
        }

        private List<Token> BitmapTokens(string text, Color baseColor)
        {
            if (!_preferBitmap || !Ready) return null;
            text = text ?? string.Empty;
            var tokens = new List<Token>(text.Length);
            var colors = new Stack<Color>();
            Color current = baseColor;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') continue;
                if (ch == '\n' || ch == '\r')
                    tokens.Add(new Token { IsBreak = true });
                else if (ch == '<' && TryColorTag(text, i, out int end, out var color))
                {
                    if (color.HasValue)
                    {
                        colors.Push(current);
                        current = color.Value;
                    }
                    else if (colors.Count > 0) current = colors.Pop();
                    i = end;
                }
                else if (char.IsSurrogate(ch) || !_glyphs.TryGetValue(ch, out var glyph)) return null;
                else tokens.Add(new Token { Glyph = glyph, Color = current, IsSpace = ch == ' ' });
            }
            return tokens;
        }

        private static IEnumerable<(int Start, int Count, float Width)> BitmapLines(List<Token> tokens, int scale, float limit, bool single = false)
        {
            int start = 0;
            float width = 0f;
            for (int i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                float advance = token.Glyph.Advance * scale;
                if (token.IsBreak || (limit > 0f && width + advance > limit && (single || i > start)))
                {
                    yield return (start, i - start, width);
                    if (single) yield break;
                    start = i;
                    width = 0f;
                }
                if (token.IsBreak) start = i + 1;
                else width += advance;
            }
            yield return (start, tokens.Count - start, width);
        }

        private void DrawBitmap(float x, float y, List<Token> tokens, int start, int count, int scale)
        {
            float cx = Mathf.Round(x);
            float cy = Mathf.Round(y);
            float atlasWidth = _atlas.width;
            float atlasHeight = _atlas.height;
            Color saved = GUI.color;
            try
            {
                for (int i = start; i < start + count; i++)
                {
                    var token = tokens[i];
                    var glyph = token.Glyph;
                    if (!token.IsSpace && glyph.Advance > 0)
                    {
                        float u = glyph.Col * Cell / atlasWidth;
                        float v = 1f - (glyph.Row + 1) * Cell / atlasHeight;
                        GUI.color = token.Color;
                        GUI.DrawTextureWithTexCoords(new Rect(cx, cy, glyph.Advance * scale, Cell * scale), _atlas,
                            new Rect(u, v, glyph.Advance / atlasWidth, Cell / atlasHeight), true);
                    }
                    cx += glyph.Advance * scale;
                }
            }
            finally { GUI.color = saved; }
        }

        internal Font SystemFont => GetSystemStyle(1, wrap: false).font;

        private GUIStyle GetSystemStyle(int scale, bool wrap)
        {
            if (_systemStyle == null)
            {
                _systemStyle = new GUIStyle
                {
                    font = CreateSystemFont(),
                    alignment = TextAnchor.UpperLeft,
                    clipping = TextClipping.Clip,
                    richText = true
                };
            }
            _systemStyle.fontSize = GlyphHeight * scale;
            _systemStyle.wordWrap = wrap;
            return _systemStyle;
        }

        private Font CreateSystemFont()
        {
            try
            {
                string[] installed = Font.GetOSInstalledFontNames();
                var names = FontPolicy.SystemFontNames(_locale, installed?.Length > 0 ? installed : null);
                if (names.Length > 0)
                {
                    _dynamicFont = Font.CreateDynamicFontFromOSFont(names, GlyphHeight);
                    if (_dynamicFont != null)
                    {
                        _dynamicFont.hideFlags = HideFlags.HideAndDontSave;
                        return _dynamicFont;
                    }
                }
            }
            catch (Exception ex)
            {
                InariOnlinePlugin.Log?.LogWarning($"[UI] {_locale} 系统字体初始化失败：{ex.Message}");
            }
            try { return UnityEngine.Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); }
            catch (Exception) { return null; }
        }

        private (GUIContent Content, Vector2 Size) LayoutSystem(string text, int scale, float width)
        {
            var style = GetSystemStyle(scale, width > 0f);
            var content = new GUIContent(SystemText(text, style.font));
            Vector2 size = width > 0f ? new Vector2(width, style.CalcHeight(content, width)) : style.CalcSize(content);
            size.y = Mathf.Max(size.y, Mathf.Max(Cell * scale, style.lineHeight));
            return (content, size);
        }

        private void DrawSystem(float x, float y, Vector2 size, GUIContent content, Color color)
        {
            _systemStyle.normal.textColor = color;
            GUI.Label(new Rect(Mathf.Round(x), Mathf.Round(y), size.x, size.y), content, _systemStyle);
        }

        private static Func<Font, int, bool> BindSupplementaryGlyphCheck()
        {
            try
            {
                // The public char overload forwards to this Unicode code-point binding in Unity 6.
                var method = typeof(Font).GetMethod(nameof(Font.HasCharacter), BindingFlags.Instance | BindingFlags.NonPublic,
                    null, new[] { typeof(int) }, null);
                return (Func<Font, int, bool>)method?.CreateDelegate(typeof(Func<Font, int, bool>));
            }
            catch (Exception) { return null; }
        }

        private bool HasSystemGlyph(Font font, int codePoint)
        {
            if (_systemGlyphs.TryGetValue(codePoint, out bool hasGlyph)) return hasGlyph;
            if (font == null) hasGlyph = codePoint < 0x7F;
            else if (codePoint <= char.MaxValue) hasGlyph = font.HasCharacter((char)codePoint);
            else hasGlyph = HasSupplementaryGlyph?.Invoke(font, codePoint) == true;
            if (_systemGlyphs.Count < 8192) _systemGlyphs[codePoint] = hasGlyph;
            return hasGlyph;
        }

        private string SystemText(string text, Font font)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var result = new StringBuilder(text.Length);
            int colorDepth = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '<')
                {
                    if (TryColorTag(text, i, out int end, out var color))
                    {
                        if (color.HasValue)
                        {
                            result.Append("<color=#").Append(ColorUtility.ToHtmlStringRGBA(color.Value)).Append('>');
                            colorDepth++;
                        }
                        else if (colorDepth > 0)
                        {
                            result.Append("</color>");
                            colorDepth--;
                        }
                        i = end;
                    }
                    else result.Append("<\u200B"); // Keep other markup literal in IMGUI rich text.
                    continue;
                }
                if (ch == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n') continue;
                    result.Append('\n');
                    continue;
                }

                int length = char.IsSurrogatePair(text, i) ? 2 : 1;
                int codePoint = length == 2 ? char.ConvertToUtf32(text, i) : ch;
                var category = CharUnicodeInfo.GetUnicodeCategory(text, i);
                bool layoutCharacter = char.IsWhiteSpace(ch) || category == UnicodeCategory.Format ||
                    (codePoint >= 0xFE00 && codePoint <= 0xFE0F) || (codePoint >= 0xE0100 && codePoint <= 0xE01EF);
                if (layoutCharacter || HasSystemGlyph(font, codePoint)) result.Append(text, i, length);
                else result.Append("[U+").Append(codePoint.ToString("X4", CultureInfo.InvariantCulture)).Append(']');
                i += length - 1;
            }
            while (colorDepth-- > 0) result.Append("</color>");
            return result.ToString();
        }
    }
}
