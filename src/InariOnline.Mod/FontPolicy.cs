using System;
using System.Collections.Generic;
using System.Linq;

namespace InariOnline.Mod
{
    internal static class FontPolicy
    {
        private static readonly string[] Korean = { "Malgun Gothic", "Noto Sans CJK KR", "Microsoft YaHei", "Yu Gothic UI", "Arial", "Apple SD Gothic Neo" };
        private static readonly string[] Chinese = { "Microsoft YaHei", "Noto Sans CJK SC", "PingFang SC", "Microsoft JhengHei" };
        private static readonly string[] Japanese = { "Yu Gothic UI", "Meiryo", "Noto Sans CJK JP", "Hiragino Sans" };
        private static readonly string[] Default = { "Segoe UI", "Noto Sans", "Arial", "DejaVu Sans" };
        private static readonly string[] Symbols =
        {
            "SimSun-ExtB", "MingLiU-ExtB", "Noto Sans Symbols 2", "Segoe UI Symbol",
            "Segoe UI Emoji", "Noto Emoji", "Noto Color Emoji", "Apple Color Emoji",
            "Tahoma", "Nirmala UI", "Leelawadee UI"
        };

        internal static bool PrefersBitmap(string locale) =>
            string.Equals(locale, "zh-CN", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(locale, "ja-JP", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(locale, "en-US", StringComparison.OrdinalIgnoreCase);

        internal static string[] SystemFontNames(string locale, IEnumerable<string> installed = null)
        {
            string language = locale?.Split('-')[0].ToLowerInvariant();
            string[] preferred = language switch
            {
                "ko" => Korean,
                "zh" => Chinese,
                "ja" => Japanese,
                _ => Default
            };
            var names = preferred.Concat(Korean).Concat(Chinese).Concat(Japanese).Concat(Default).Concat(Symbols)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            if (installed != null) names = names.Intersect(installed, StringComparer.OrdinalIgnoreCase);
            return names.ToArray();
        }
    }
}
