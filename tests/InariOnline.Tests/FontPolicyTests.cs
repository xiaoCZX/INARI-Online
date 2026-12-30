using InariOnline.Mod;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class FontPolicyTests
    {
        [Theory]
        [InlineData("zh-CN", true)]
        [InlineData("ja-jp", true)]
        [InlineData("en-US", true)]
        [InlineData("ko-KR", false)]
        [InlineData("fr-FR", false)]
        [InlineData(null, false)]
        public void Only_Seed_Bitmap_Locales_Prefer_Zpix(string locale, bool prefersBitmap)
        {
            Assert.Equal(prefersBitmap, FontPolicy.PrefersBitmap(locale));
        }

        [Fact]
        public void Korean_Fonts_Use_Priority_Order_Among_Installed_Faces()
        {
            var installed = new[] { "Arial", "yu gothic ui", "Malgun Gothic", "Noto Sans CJK KR", "Microsoft YaHei", "Segoe UI Emoji" };
            Assert.Equal(new[] { "Malgun Gothic", "Noto Sans CJK KR", "Microsoft YaHei", "Yu Gothic UI", "Arial", "Segoe UI Emoji" },
                FontPolicy.SystemFontNames("ko-KR", installed));
        }

        [Fact]
        public void Bitmap_Locales_And_New_Languages_Have_System_Fallbacks()
        {
            var installed = new[] { "Malgun Gothic", "Segoe UI", "Microsoft YaHei", "Yu Gothic UI", "Segoe UI Symbol" };
            Assert.Equal("Microsoft YaHei", FontPolicy.SystemFontNames("zh-CN", installed)[0]);
            Assert.Equal("Yu Gothic UI", FontPolicy.SystemFontNames("ja-JP", installed)[0]);
            Assert.Equal("Segoe UI", FontPolicy.SystemFontNames("fr-FR", installed)[0]);
            Assert.Contains("Malgun Gothic", FontPolicy.SystemFontNames("en-US", installed));
            Assert.Contains("Segoe UI Symbol", FontPolicy.SystemFontNames("en-US", installed));
        }
    }
}
