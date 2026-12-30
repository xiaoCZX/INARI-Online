using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace InariOnline.Mod
{
    /// <summary>
    /// Zpix（最像素）位图字体渲染器：加载由 tools/bake_zpix_atlas.py 预烘焙的 12px 字形图集（PNG + TSV），
    /// 用 GUI.DrawTextureWithTexCoords 逐字绘制。缺少图集时改用系统字体。
    /// 支持最小富文本：&lt;color=#RRGGBB&gt;…&lt;/color&gt;、换行与按宽度自动折行（英文按字符折行）。
    /// </summary>
    public sealed class ZpixBitmapFont
    {
        public const int Cell = 16;
        public const int GlyphHeight = 12;
        public int Columns { get; private set; } = 128;
        public string Status { get; private set; } = "未加载";

        private struct Glyph
        {
            public byte Advance;
            public ushort Col;
            public ushort Row;
        }

        public struct Token
        {
            public char Ch;
            public Color Color;
            public bool IsBreak;
        }

        private readonly Dictionary<int, Glyph> _glyphs = new Dictionary<int, Glyph>(8192);
        private Texture2D _atlas;
        private int _atlasW, _atlasH;
        private Glyph _missing;
        private GUIStyle _fallbackStyle;

        public static ZpixBitmapFont Load()
        {
            var f = new ZpixBitmapFont();
            f.LoadInternal();
            return f;
        }

        private void LoadInternal()
        {
            try
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? ".";
                string png = Path.Combine(dir, "zpix-atlas.png");
                string tsv = Path.Combine(dir, "zpix-atlas.tsv");
                if (!File.Exists(png) || !File.Exists(tsv))
                {
                    Status = "缺少 Zpix 位图图集，回退系统字体";
                    return;
                }
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false)
                {
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave
                };
                if (!ImageConversion.LoadImage(tex, File.ReadAllBytes(png), false))
                {
                    Status = "zpix-atlas.png 解码失败，回退默认字体";
                    return;
                }
                tex.filterMode = FilterMode.Point;
                tex.wrapMode = TextureWrapMode.Clamp;
                _atlas = tex;
                _atlasW = tex.width;
                _atlasH = tex.height;
                foreach (var raw in File.ReadAllLines(tsv))
                {
                    if (raw.Length == 0 || raw[0] == '#') continue;
                    var parts = raw.Split('\t');
                    if (parts.Length < 4) continue;
                    int cp = int.Parse(parts[0], CultureInfo.InvariantCulture);
                    _glyphs[cp] = new Glyph
                    {
                        Advance = (byte)Math.Min(255, int.Parse(parts[1], CultureInfo.InvariantCulture)),
                        Col = (ushort)int.Parse(parts[2], CultureInfo.InvariantCulture),
                        Row = (ushort)int.Parse(parts[3], CultureInfo.InvariantCulture)
                    };
                }
                _glyphs.TryGetValue('?', out _missing);
                if (_glyphs.Count == 0)
                {
                    Status = "zpix-atlas.tsv 为空";
                    _atlas = null;
                    return;
                }
                Status = $"Zpix 位图字体已加载（{_glyphs.Count} 字形，{_atlasW}x{_atlasH}）";
            }
            catch (Exception ex)
            {
                _atlas = null;
                Status = "Zpix 位图字体加载异常：" + ex.GetType().Name;
            }
        }

        public bool Ready => _atlas != null && _glyphs.Count > 0;
        public int LineHeight(int scale) => (GlyphHeight + 4) * scale;
        public int Adv(char ch, int scale) => (TryGlyph(ch, out var g) ? g.Advance : 6) * scale;

        private bool TryGlyph(char ch, out Glyph glyph)
        {
            if (_glyphs.TryGetValue(ch, out glyph)) return true;
            glyph = _missing;
            return false;
        }

        public string StripTags(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('<') < 0) return text ?? string.Empty;
            var sb = new StringBuilder(text.Length);
            int i = 0;
            while (i < text.Length)
            {
                if (text[i] == '<')
                {
                    int end = text.IndexOf('>', i + 1);
                    if (end > i)
                    {
                        var tag = text.Substring(i + 1, end - i - 1);
                        if (tag.StartsWith("color=", StringComparison.OrdinalIgnoreCase) || tag == "/color")
                        {
                            i = end + 1;
                            continue;
                        }
                    }
                }
                sb.Append(text[i++]);
            }
            return sb.ToString();
        }

        public float MeasureHeight(string text, int scale, float maxWidth)
        {
            if (!Ready)
                return FallbackStyle(scale, true).CalcHeight(new GUIContent(StripTags(text)), Mathf.Max(1f, maxWidth));
            return Wrap(text, scale, maxWidth, Color.white).Count * LineHeight(scale);
        }

        public float MeasureWidth(string text, int scale)
        {
            if (!Ready) return FallbackStyle(scale, false).CalcSize(new GUIContent(StripTags(text))).x;
            float w = 0f;
            foreach (var t in Tokenize(text ?? string.Empty, Color.white))
            {
                if (t.IsBreak) continue;
                w += Adv(t.Ch, scale);
            }
            return w;
        }

        private GUIStyle FallbackStyle(int scale, bool wrap)
        {
            if (_fallbackStyle == null)
            {
                _fallbackStyle = new GUIStyle { clipping = TextClipping.Clip };
                try
                {
                    _fallbackStyle.font = Font.CreateDynamicFontFromOSFont(
                        new[] { "Microsoft YaHei", "Microsoft JhengHei", "SimHei", "SimSun", "Arial" }, GlyphHeight * 2);
                }
                catch (Exception) { }
            }
            _fallbackStyle.fontSize = GlyphHeight * scale;
            _fallbackStyle.wordWrap = wrap;
            return _fallbackStyle;
        }

        private static List<Token> Tokenize(string text, Color baseColor)
        {
            var tokens = new List<Token>(text.Length + 4);
            var stack = new Stack<Color>();
            var current = baseColor;
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (c == '\r') { i++; continue; }
                if (c == '\n')
                {
                    tokens.Add(new Token { IsBreak = true, Color = current });
                    i++;
                    continue;
                }
                if (c == '<')
                {
                    int end = text.IndexOf('>', i + 1);
                    if (end > i)
                    {
                        var tag = text.Substring(i + 1, end - i - 1);
                        if (tag.StartsWith("color=", StringComparison.OrdinalIgnoreCase))
                        {
                            var hex = tag.Substring(6).TrimStart('#');
                            if (ColorUtility.TryParseHtmlString("#" + hex, out var col))
                            {
                                stack.Push(current);
                                current = col;
                                i = end + 1;
                                continue;
                            }
                        }
                        else if (tag == "/color")
                        {
                            current = stack.Count > 0 ? stack.Pop() : baseColor;
                            i = end + 1;
                            continue;
                        }
                    }
                }
                tokens.Add(new Token { Ch = c, Color = current });
                i++;
            }
            return tokens;
        }

        /// <summary>按像素宽度折行；返回每行的 token 列表。</summary>
        public List<List<Token>> Wrap(string text, int scale, float maxWidth, Color baseColor)
        {
            var all = Tokenize(text ?? string.Empty, baseColor);
            var lines = new List<List<Token>>();
            var line = new List<Token>();
            float w = 0f;
            foreach (var t in all)
            {
                if (t.IsBreak)
                {
                    lines.Add(line);
                    line = new List<Token>();
                    w = 0f;
                    continue;
                }
                float cw = Adv(t.Ch, scale);
                if (maxWidth > 0f && line.Count > 0 && w + cw > maxWidth)
                {
                    lines.Add(line);
                    line = new List<Token>();
                    w = 0f;
                }
                line.Add(t);
                w += cw;
            }
            lines.Add(line);
            return lines;
        }

        /// <summary>在 (x, y) 绘制单行文本（不做折行），返回绘制宽度。</summary>
        public float DrawLine(float x, float y, string text, int scale, Color baseColor, int maxChars = int.MaxValue)
        {
            if (!Ready) return 0f;
            var tokens = Tokenize(text ?? string.Empty, baseColor);
            return DrawLine(x, y, tokens, scale, baseColor, maxChars);
        }

        private float DrawLine(float x, float y, List<Token> tokens, int scale, Color baseColor, int maxChars = int.MaxValue)
        {
            float cx = Mathf.Round(x);
            float cy = Mathf.Round(y);
            var saved = GUI.color;
            int drawn = 0;
            try
            {
                foreach (var t in tokens)
                {
                    if (t.IsBreak || drawn >= maxChars) break;
                    drawn++;
                    bool found = TryGlyph(t.Ch, out var g);
                    if (found || _glyphs.Count > 0)
                    {
                        if (t.Ch != ' ')
                        {
                            // 图集按 16px 网格排布；只取该字形前 advance 像素宽的有效区域
                            float u = g.Col * Cell / (float)_atlasW;
                            float v = 1f - (g.Row * Cell + Cell) / (float)_atlasH;
                            float w = g.Advance / (float)_atlasW;
                            float h = Cell / (float)_atlasH;
                            GUI.color = t.Color;
                            GUI.DrawTextureWithTexCoords(new Rect(cx, cy, g.Advance * scale, Cell * scale), _atlas, new Rect(u, v, w, h), true);
                        }
                        cx += g.Advance * scale;
                    }
                    else
                    {
                        cx += 6 * scale;
                    }
                }
            }
            finally
            {
                GUI.color = saved;
            }
            return cx - Mathf.Round(x);
        }

        /// <summary>自动折行绘制，返回占用高度（像素）。</summary>
        public float DrawWrapped(float x, float y, string text, int scale, float maxWidth, Color baseColor)
        {
            if (!Ready)
            {
                var style = FallbackStyle(scale, true);
                style.normal.textColor = baseColor;
                var content = new GUIContent(StripTags(text));
                float height = style.CalcHeight(content, Mathf.Max(1f, maxWidth));
                GUI.Label(new Rect(x, y, maxWidth, height), content, style);
                return height;
            }
            var lines = Wrap(text, scale, maxWidth, baseColor);
            float cy = y;
            int lh = LineHeight(scale);
            foreach (var line in lines)
            {
                DrawLine(x, cy, line, scale, baseColor);
                cy += lh;
            }
            return cy - y;
        }

        /// <summary>不折行，返回实际宽度。超过 maxWidth 时截断（用于按钮文本）。</summary>
        public float DrawSingle(float x, float y, string text, int scale, Color baseColor, float maxWidth)
        {
            if (!Ready)
            {
                var style = FallbackStyle(scale, false);
                style.normal.textColor = baseColor;
                var content = new GUIContent(StripTags(text));
                float width = style.CalcSize(content).x;
                if (maxWidth > 0f) width = Mathf.Min(width, maxWidth);
                GUI.Label(new Rect(x, y, width, LineHeight(scale)), content, style);
                return width;
            }
            var tokens = Tokenize(text ?? string.Empty, baseColor);
            float w = 0f;
            int count = 0;
            foreach (var t in tokens)
            {
                if (t.IsBreak) break;
                float cw = Adv(t.Ch, scale);
                if (maxWidth > 0f && w + cw > maxWidth) break;
                w += cw;
                count++;
            }
            DrawLine(x, y, tokens, scale, baseColor, count);
            return w;
        }
    }
}
