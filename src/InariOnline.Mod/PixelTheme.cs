using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using UnityEngine;

namespace InariOnline.Mod
{
    /// <summary>
    /// 像素风 IMGUI 主题：与游戏气质一致的深色底 + 金/紫描边 + 方角像素边框；文字使用 Zpix（最像素）字体。
    /// 字体从插件目录的 zpix.ttf 以进程级私有方式临时注册（不写入系统字体目录，退出不残留），
    /// 再用 Font.CreateDynamicFontFromOSFont 创建动态字体。找不到字体时自动退回默认字体，不影响功能。
    /// </summary>
    public sealed class PixelTheme
    {
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int AddFontResourceExW(string lpszFilename, uint fl, IntPtr pdv);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool RemoveFontResourceExW(string lpFileName, uint fl, IntPtr pdv);

        private const uint FR_PRIVATE = 0x10;

        // 调色板：游戏是东方神话 + 蒸汽朋克像素风，采用墨黑/暗紫底 + 鎏金描边 + 青绿高亮
        public static readonly Color ColInk = new Color32(0x12, 0x10, 0x1A, 0xF2);
        public static readonly Color ColPanel = new Color32(0x1B, 0x17, 0x28, 0xF2);
        public static readonly Color ColPanelLight = new Color32(0x24, 0x1F, 0x36, 0xF2);
        public static readonly Color ColBorder = new Color32(0x8E, 0x7C, 0xC0, 0xFF);
        public static readonly Color ColBorderDark = new Color32(0x3C, 0x33, 0x55, 0xFF);
        public static readonly Color ColGold = new Color32(0xE8, 0xC1, 0x70, 0xFF);
        public static readonly Color ColTeal = new Color32(0x5F, 0xD3, 0xC4, 0xFF);
        public static readonly Color ColText = new Color32(0xED, 0xE6, 0xD6, 0xFF);
        public static readonly Color ColMuted = new Color32(0xA8, 0xA0, 0xB8, 0xFF);
        public static readonly Color ColDanger = new Color32(0xE0, 0x70, 0x70, 0xFF);
        public static readonly Color ColSuccess = new Color32(0x8F, 0xD1, 0x8F, 0xFF);

        public Font Font { get; private set; }
        public string FontStatus { get; private set; } = "未加载";
        public string FontPath { get; private set; }

        public GUIStyle Window { get; private set; }
        public GUIStyle Title { get; private set; }
        public GUIStyle SubTitle { get; private set; }
        public GUIStyle Label { get; private set; }
        public GUIStyle Small { get; private set; }
        public GUIStyle Muted { get; private set; }
        public GUIStyle Button { get; private set; }
        public GUIStyle ButtonSmall { get; private set; }
        public GUIStyle Box { get; private set; }

        private Texture2D _panelTex;
        private Texture2D _buttonTex, _buttonHoverTex, _buttonActiveTex, _boxTex;

        public static PixelTheme Create()
        {
            var t = new PixelTheme();
            t.Build();
            return t;
        }

        private void Build()
        {
            TryLoadZpixFont();
            _panelTex = MakeNineSlice(24, 24, (x, y, w, h) =>
            {
                bool outer = x < 2 || y < 2 || x >= w - 2 || y >= h - 2;
                bool inner = x == 2 || y == 2 || x == w - 3 || y == h - 3;
                if (outer) return ColBorder;
                if (inner) return ColInk;
                // 四角金色铆钉
                if ((x == 3 || x == w - 4) && (y == 3 || y == h - 4)) return ColGold;
                return ColPanel;
            });
            _boxTex = MakeNineSlice(16, 16, (x, y, w, h) =>
            {
                if (x == 0 || y == 0 || x == w - 1 || y == h - 1) return ColBorderDark;
                if (x == 1 || y == 1) return ColPanelLight;
                return ColInk;
            });
            _buttonTex = MakeButton(new Color32(0x2E, 0x27, 0x47, 0xFF), new Color32(0x9A, 0x88, 0xCC, 0xFF), new Color32(0x17, 0x14, 0x24, 0xFF));
            _buttonHoverTex = MakeButton(new Color32(0x3D, 0x34, 0x5E, 0xFF), new Color32(0xC9, 0xB6, 0xF0, 0xFF), new Color32(0x1D, 0x18, 0x2E, 0xFF));
            _buttonActiveTex = MakeButton(new Color32(0x21, 0x1C, 0x33, 0xFF), new Color32(0x5F, 0xD3, 0xC4, 0xFF), new Color32(0x12, 0x10, 0x1A, 0xFF));

            Font uiFont = Font != null ? Font : GUI.skin.font;

            Window = new GUIStyle
            {
                font = uiFont,
                border = new RectOffset(8, 8, 8, 8),
                padding = new RectOffset(14, 14, 10, 12),
                margin = new RectOffset(0, 0, 0, 0),
            };
            Window.normal.background = _panelTex;

            Title = MakeLabel(uiFont, 24, ColGold, FontStyle.Normal);
            SubTitle = MakeLabel(uiFont, 12, ColTeal, FontStyle.Normal);
            Label = MakeLabel(uiFont, 12, ColText, FontStyle.Normal);
            Label.padding = new RectOffset(0, 0, 2, 2);
            Small = MakeLabel(uiFont, 12, ColMuted, FontStyle.Normal);
            Small.fontSize = 12;
            Muted = MakeLabel(uiFont, 12, ColMuted, FontStyle.Normal);

            Button = MakeButtonStyle(uiFont, 12);
            ButtonSmall = MakeButtonStyle(uiFont, 12);
            ButtonSmall.fontSize = 12;

            Box = new GUIStyle
            {
                font = uiFont,
                fontSize = 12,
                richText = true,
                wordWrap = true,
                border = new RectOffset(4, 4, 4, 4),
                padding = new RectOffset(8, 8, 6, 6),
                margin = new RectOffset(0, 0, 2, 2),
            };
            Box.normal.background = _boxTex;
            Box.normal.textColor = ColText;
        }

        private static GUIStyle MakeLabel(Font font, int size, Color color, FontStyle style)
        {
            var s = new GUIStyle
            {
                font = font,
                fontSize = size,
                fontStyle = style,
                richText = true,
                wordWrap = true,
                alignment = TextAnchor.UpperLeft,
                clipping = TextClipping.Clip,
                padding = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(0, 0, 1, 1),
            };
            s.normal.textColor = color;
            return s;
        }

        private GUIStyle MakeButtonStyle(Font font, int size)
        {
            var s = new GUIStyle
            {
                font = font,
                fontSize = size,
                richText = true,
                alignment = TextAnchor.MiddleCenter,
                border = new RectOffset(5, 5, 5, 5),
                padding = new RectOffset(10, 10, 6, 7),
                margin = new RectOffset(2, 2, 2, 2),
                fixedHeight = 28,
            };
            s.normal.background = _buttonTex;
            s.hover.background = _buttonHoverTex;
            s.active.background = _buttonActiveTex;
            s.focused.background = _buttonHoverTex;
            s.normal.textColor = ColText;
            s.hover.textColor = Color.white;
            s.active.textColor = ColTeal;
            s.focused.textColor = ColText;
            return s;
        }

        private static Texture2D MakeButton(Color fill, Color light, Color dark)
        {
            const int w = 16, h = 16;
            return MakeNineSlice(w, h, (x, y, _, __) =>
            {
                if (x == 0 || y == 0) return dark;
                if (x == 1 || y == 1) return light;
                if (x == w - 1 || y == h - 1) return dark;
                if (x == w - 2 || y == h - 2) return dark;
                return fill;
            });
        }

        private static Texture2D MakeNineSlice(int w, int h, Func<int, int, int, int, Color> pixel)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            var colors = new Color[w * h];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    colors[y * w + x] = pixel(x, y, w, h);
                }
            }
            tex.SetPixels(colors);
            tex.Apply(false, true);
            return tex;
        }

        private void TryLoadZpixFont()
        {
            try
            {
                string dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? ".";
                string path = Path.Combine(dir, "zpix.ttf");
                FontPath = path;
                if (!File.Exists(path))
                {
                    FontStatus = "未找到 zpix.ttf，使用默认字体";
                    InariOnlinePlugin.Log.LogWarning("[UI] " + FontStatus + "：" + path);
                    return;
                }
                // FR_PRIVATE：仅当前进程可见，不修改系统字体目录；返回 0 表示加载失败（可能已加载过）
                int added = AddFontResourceExW(path, FR_PRIVATE, IntPtr.Zero);
                var font = Font.CreateDynamicFontFromOSFont(new[] { "Zpix", "Zpix (最像素)", "Zpix Regular" }, 24);
                if (font != null)
                {
                    Font = font;
                    FontStatus = $"Zpix 已加载（AddFontResourceEx={added}）";
                }
                else
                {
                    FontStatus = "Zpix 注册失败，使用默认字体";
                }
                InariOnlinePlugin.Log.LogInfo($"[UI] {FontStatus}；path={path}；fontNames={(font != null && font.fontNames != null ? string.Join("/", font.fontNames) : "null")}");
            }
            catch (Exception ex)
            {
                FontStatus = "字体加载异常：" + ex.GetType().Name;
                InariOnlinePlugin.Log.LogWarning("[UI] Zpix 加载异常，回退默认字体：" + ex.Message);
            }
        }
    }
}
