using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using InariOnline.Core.Localization;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class LocalizationTests
    {
        private static readonly string[] PackagedLocales = { "zh-CN", "ja-JP", "ko-KR", "en-US" };

        [Fact]
        public void Packaged_Languages_Are_Independent_Complete_And_Consistent()
        {
            var tables = new List<LanguageTable>();
            foreach (string locale in PackagedLocales)
            {
                string path = Path.Combine(LanguageDirectory, locale + ".json");
                Assert.True(File.Exists(path), path);
                var table = LanguageTable.Load(path);
                Assert.Equal(locale, table.Locale);
                Assert.NotEmpty(table.Info.DisplayName);
                Assert.NotEmpty(table.Info.Version);
                Assert.All(table.Strings, pair => Assert.False(string.IsNullOrEmpty(pair.Value)));
                tables.Add(table);
            }

            Assert.Equal(100, tables[0].Strings.Count);
            Assert.All(tables, table => Assert.Equal(tables[0].Strings.Count, table.Strings.Count));
            var validation = LanguageTableValidator.Validate(tables);
            Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));
        }

        [Fact]
        public void Catalog_Loads_Each_File_And_Isolates_Bad_And_Missing_Files()
        {
            string root = CreateTempDirectory();
            try
            {
                File.Copy(Path.Combine(LanguageDirectory, "en-US.json"), Path.Combine(root, "en-US.json"));
                File.Copy(Path.Combine(LanguageDirectory, "zh-CN.json"), Path.Combine(root, "zh-CN.json"));
                File.WriteAllText(Path.Combine(root, "fr-FR.json"),
                    "{\"schema\":1,\"locale\":\"fr-FR\",\"displayName\":\"Français\",\"version\":\"0.1.0\",\"strings\":{\"common.ok\":\"D'accord\"}}", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(root, "broken.json"), "{ this is not valid JSON", new UTF8Encoding(false));

                var catalog = LanguageCatalog.LoadFromDirectory(root, out var reports);

                Assert.Equal(4, reports.Count);
                Assert.Equal(3, reports.Count(report => report.Loaded));
                Assert.Contains(reports, report => !report.Loaded && report.Locale == "broken");
                Assert.Equal("D'accord", catalog.GetRaw("common.ok", "fr-FR"));
                Assert.Equal("Join", catalog.GetRaw("common.join", "fr-FR"));
                Assert.Contains("fr-FR", catalog.AvailableLocales);

                File.Delete(Path.Combine(root, "zh-CN.json"));
                var withoutChinese = LanguageCatalog.LoadFromDirectory(root, out var secondReports);
                Assert.Equal(3, secondReports.Count);
                Assert.Contains("en-US", withoutChinese.AvailableLocales);
                Assert.DoesNotContain("zh-CN", withoutChinese.AvailableLocales);
            }
            finally
            {
                DeleteTempDirectory(root);
            }
        }

        [Fact]
        public void ResolveLocale_Uses_Game_Language_Then_System_Then_English()
        {
            var catalog = LoadPackagedCatalog();
            var available = PackagedLocales;

            Assert.Equal("zh-CN", catalog.ResolveLocale("Auto", "schinese", "en-US", available));
            Assert.Equal("en-US", catalog.ResolveLocale("auto", "english", "ja-JP", available));
            Assert.Equal("ja-JP", catalog.ResolveLocale("auto", "japanese", "en-US", available));
            Assert.Equal("ko-KR", catalog.ResolveLocale("auto", "koreana", "en-US", available));
            Assert.Equal("zh-CN", catalog.ResolveLocale("auto", "tchinese", "en-US", available));
            Assert.Equal("ja-JP", catalog.ResolveLocale("auto", "new-language", "ja-JP", available));
            Assert.Equal("en-US", catalog.ResolveLocale("auto", "new-language", "unknown", available));
            Assert.Equal("ja-JP", catalog.ResolveLocale("ja", "schinese", "en-US", available));
            Assert.Equal("en-US", catalog.ResolveLocale("fr-FR", "japanese", "ko-KR", available));

            var withTraditional = available.Concat(new[] { "zh-TW" }).ToArray();
            Assert.Equal("zh-TW", catalog.ResolveLocale("auto", "tchinese", "en-US", withTraditional));
        }

        [Fact]
        public void Placeholder_Formatting_Is_Safe_For_Indexed_Named_Missing_And_Invalid_Arguments()
        {
            var named = new Dictionary<string, object> { ["name"] = "Nia" };
            Assert.Equal("Hello A Nia", PlaceholderFormatter.Format("Hello {0} {name}", new object[] { "A" }, named));
            Assert.Equal("Hello {0}", PlaceholderFormatter.Format("Hello {0}", Array.Empty<object>(), null));
            Assert.Equal("Hello {name}", PlaceholderFormatter.Format("Hello {name}", null, new Dictionary<string, object>()));
            Assert.Equal("Hello {0", PlaceholderFormatter.Format("Hello {0", new object[] { "A" }, null));
            Assert.Equal("Hello {0:bad}", PlaceholderFormatter.Format("Hello {0:bad}", new object[] { "A" }, null));
            Assert.Equal("Hello {0}", PlaceholderFormatter.Format("Hello {0}", new object[] { null }, null));
            Assert.Equal("{x}", PlaceholderFormatter.Format("{{x}}", null, null));
            Assert.True(PlaceholderFormatter.HasMatchingTokens("{0} {name}", "{name} {0}"));
            Assert.False(PlaceholderFormatter.HasMatchingTokens("{0}", "{name}"));
        }

        [Fact]
        public void Missing_Keys_Use_English_Chinese_Then_Key_And_Report_Once()
        {
            var catalog = LoadPackagedCatalog();
            int reportCount = 0;
            catalog.MissingKeyReporter = _ => reportCount++;

            Assert.Equal("Join", catalog.GetRaw("common.join", "fr-FR"));
            Assert.Equal("only Chinese", catalog.GetRaw("only.chinese", "fr-FR"));
            Assert.Equal("missing.key", catalog.GetRaw("missing.key", "fr-FR"));
            Assert.Equal("missing.key", catalog.GetRaw("missing.key", "fr-FR"));
            Assert.Equal(1, reportCount);
            Assert.Equal(2, catalog.GetMissingKeyCounts()["missing.key"]);
        }

        [Fact]
        public void Invalid_Language_Metadata_Is_Rejected()
        {
            Assert.Throws<InvalidDataException>(() => LanguageTable.Parse(
                "{\"schema\":2,\"locale\":\"en-US\",\"displayName\":\"English\",\"version\":\"1\",\"strings\":{\"x\":\"x\"}}"));
            Assert.Throws<InvalidDataException>(() => LanguageTable.Parse(
                "{\"schema\":1,\"locale\":\"ja-JP\",\"displayName\":\"English\",\"version\":\"1\",\"strings\":{\"x\":\"x\"}}", "en-US"));
            Assert.Throws<InvalidDataException>(() => LanguageTable.Parse(
                "{\"schema\":1,\"locale\":\"en-US\",\"displayName\":\"English\",\"version\":\"1\",\"strings\":{\"\":\"x\"}}"));
        }

        [Fact]
        public void LocalizedText_And_Registry_Expose_Translation_Metadata()
        {
            var catalog = LoadPackagedCatalog();
            var text = new LocalizedText("session.reconnect_attempt", 3);
            Assert.Equal("Reconnecting (attempt 3)", text.Format(catalog, "en-US"));

            var registry = new LanguageRegistry(catalog);
            var languages = registry.GetLanguages();
            Assert.Equal(4, languages.Count);
            Assert.True(registry.TryGet("ja", out var japanese));
            Assert.Equal("日本語", japanese.DisplayName);
            Assert.Equal(100, japanese.StringCount);
        }

        private static LanguageCatalog LoadPackagedCatalog()
        {
            var catalog = LanguageCatalog.LoadFromDirectory(LanguageDirectory, out var reports);
            Assert.Equal(4, reports.Count(report => report.Loaded));
            catalog.Register(new LanguageTable(
                new LanguageInfo(1, "zh-CN", "简体中文", "test"),
                new Dictionary<string, string> { ["only.chinese"] = "only Chinese" }));
            return catalog;
        }

        private static string LanguageDirectory
        {
            get
            {
                var directory = new DirectoryInfo(AppContext.BaseDirectory);
                while (directory != null)
                {
                    string candidate = Path.Combine(directory.FullName, "assets", "lang");
                    if (Directory.Exists(candidate)) return candidate;
                    directory = directory.Parent;
                }
                throw new DirectoryNotFoundException("Could not locate assets/lang.");
            }
        }

        private static string CreateTempDirectory()
        {
            string path = Path.Combine(Path.GetTempPath(), "inari-localization-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static void DeleteTempDirectory(string path)
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
    }
}
