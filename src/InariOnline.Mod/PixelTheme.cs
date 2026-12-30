using System;
using UnityEngine;

namespace InariOnline.Mod
{
    /// <summary>
    /// 像素风 IMGUI 主题：与游戏气质一致的墨色底 + 金/紫描边 + 方角像素边框（9-slice 运行时生成，Point 过滤）。
    /// 文字由 Zpix 位图图集或当前语言的系统字体绘制。
    /// </summary>
    public sealed class PixelTheme : IDisposable
    {
        public static readonly Color ColInk = new Color32(0x12, 0x10, 0x1A, 0xF2);
        public static readonly Color ColPanel = new Color32(0x1B, 0x17, 0x28, 0xF2);
        public static readonly Color ColPanelLight = new Color32(0x24, 0x1F, 0x36, 0xF2);
        public static readonly Color ColBorder = new Color32(0x8E, 0x7C, 0xC0, 0xFF);
        public static readonly Color ColBorderDark = new Color32(0x3C, 0x33, 0x55, 0xFF);
        public static readonly Color ColGold = new Color32(0xE8, 0xC1, 0x70, 0xFF);
        public static readonly Color ColTeal = new Color32(0x5F, 0xD3, 0xC4, 0xFF);
        public static readonly Color ColText = new Color32(0xED, 0xE6, 0xD6, 0xFF);
        public static readonly Color ColMuted = new Color32(0xA8, 0xA0, 0xB8, 0xFF);
        public static readonly Color ColDim = new Color32(0x7A, 0x72, 0x8E, 0xFF);
        public static readonly Color ColDanger = new Color32(0xE0, 0x70, 0x70, 0xFF);
        public static readonly Color ColSuccess = new Color32(0x8F, 0xD1, 0x8F, 0xFF);
        public static readonly Color ColButtonFill = new Color32(0x2E, 0x27, 0x47, 0xFF);
        public static readonly Color ColButtonHover = new Color32(0x3D, 0x34, 0x5E, 0xFF);
        public static readonly Color ColButtonActive = new Color32(0x21, 0x1C, 0x33, 0xFF);

        public ZpixBitmapFont Text { get; private set; }
        public GUIStyle Window { get; private set; }
        public GUIStyle Box { get; private set; }
        public GUIStyle Button { get; private set; }
        public GUIStyle ButtonHover { get; private set; }
        public GUIStyle ButtonActive { get; private set; }
        public GUIStyle ButtonDisabled { get; private set; }
        public GUIStyle TextField { get; private set; }

        private Texture2D _panelTex, _boxTex, _buttonTex, _buttonHoverTex, _buttonActiveTex, _buttonDisabledTex;

        public static PixelTheme Create()
        {
            var t = new PixelTheme();
            t.Build();
            return t;
        }

        internal void ApplyLanguage() => Text.ApplyLanguage(Localization.CurrentLocale);

        public void Dispose()
        {
            Text?.Dispose();
            foreach (var texture in new[] { _panelTex, _boxTex, _buttonTex, _buttonHoverTex, _buttonActiveTex, _buttonDisabledTex })
                if (texture != null) UnityEngine.Object.Destroy(texture);
        }

        private void Build()
        {
            Text = ZpixBitmapFont.Load();

            _panelTex = MakeNineSlice(24, 24, (x, y, w, h) =>
            {
                bool outer = x < 2 || y < 2 || x >= w - 2 || y >= h - 2;
                bool inner = x == 2 || y == 2 || x == w - 3 || y == h - 3;
                if (outer) return ColBorder;
                if (inner) return ColInk;
                if ((x == 3 || x == w - 4) && (y == 3 || y == h - 4)) return ColGold; // 四角金色铆钉
                if (y == 4 || x == 4) return ColPanelLight; // 顶部/左侧 1px 高光
                return ColPanel;
            });
            _boxTex = MakeNineSlice(16, 16, (x, y, w, h) =>
            {
                if (x == 0 || y == 0 || x == w - 1 || y == h - 1) return ColBorderDark;
                if (x == 1 || y == 1) return ColPanelLight;
                return ColInk;
            });
            _buttonTex = MakeButton(ColButtonFill, new Color32(0x9A, 0x88, 0xCC, 0xFF), new Color32(0x17, 0x14, 0x24, 0xFF));
            _buttonHoverTex = MakeButton(ColButtonHover, new Color32(0xC9, 0xB6, 0xF0, 0xFF), new Color32(0x1D, 0x18, 0x2E, 0xFF));
            _buttonActiveTex = MakeButton(ColButtonActive, ColTeal, new Color32(0x12, 0x10, 0x1A, 0xFF));
            _buttonDisabledTex = MakeButton(new Color32(0x1F, 0x1C, 0x28, 0xFF), new Color32(0x3A, 0x35, 0x48, 0xFF), new Color32(0x12, 0x10, 0x18, 0xFF));

            Window = new GUIStyle
            {
                border = new RectOffset(8, 8, 8, 8),
                padding = new RectOffset(12, 12, 10, 12),
                margin = new RectOffset(0, 0, 0, 0)
            };
            Window.normal.background = _panelTex;

            Box = new GUIStyle
            {
                border = new RectOffset(4, 4, 4, 4),
                padding = new RectOffset(8, 8, 6, 6),
                margin = new RectOffset(0, 0, 2, 2)
            };
            Box.normal.background = _boxTex;

            Button = MakeButtonStyle(_buttonTex);
            ButtonHover = MakeButtonStyle(_buttonHoverTex);
            ButtonActive = MakeButtonStyle(_buttonActiveTex);
            ButtonDisabled = MakeButtonStyle(_buttonDisabledTex);

            TextField = new GUIStyle
            {
                // 注意：GUI.skin 只能在 OnGUI 内访问；PixelTheme 可能在 Start 等非 OnGUI 阶段创建，访问会抛异常并中断调用方后续初始化
                fontSize = 24,
                richText = false,
                alignment = TextAnchor.MiddleLeft,
                border = new RectOffset(4, 4, 4, 4),
                padding = new RectOffset(10, 10, 6, 6),
                clipping = TextClipping.Clip
            };
            TextField.normal.background = _boxTex;
            TextField.focused.background = _boxTex;
            TextField.hover.background = _boxTex;
            TextField.active.background = _boxTex;
            TextField.normal.textColor = ColText;
            TextField.focused.textColor = ColGold;
            TextField.hover.textColor = ColText;
            TextField.active.textColor = ColText;
        }

        private static GUIStyle MakeButtonStyle(Texture2D tex)
        {
            var s = new GUIStyle
            {
                border = new RectOffset(5, 5, 5, 5),
                padding = new RectOffset(8, 8, 5, 6),
                margin = new RectOffset(2, 2, 2, 2)
            };
            s.normal.background = tex;
            s.hover.background = tex;
            s.active.background = tex;
            s.focused.background = tex;
            return s;
        }

        private static Texture2D MakeButton(Color fill, Color light, Color dark)
        {
            const int w = 16, h = 16;
            return MakeNineSlice(w, h, (x, y, _, __) =>
            {
                if (x == 0 || y == 0) return dark;
                if (x == 1 || y == 1) return light;
                if (x >= w - 2 || y >= h - 2) return dark;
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
                for (int x = 0; x < w; x++)
                    colors[y * w + x] = pixel(x, y, w, h);
            tex.SetPixels(colors);
            tex.Apply(false, true);
            return tex;
        }
    }
}
