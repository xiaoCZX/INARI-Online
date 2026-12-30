using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using InariOnline.Core.Localization;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using InariOnline.Mod;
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
                Assert.All(table.Strings, pair => Assert.False(string.IsNullOrWhiteSpace(pair.Value)));
                Assert.Equal(table.Strings.Keys.OrderBy(key => key, StringComparer.Ordinal), table.Strings.Keys);
                tables.Add(table);
            }

            Assert.True(tables[0].Strings.Count >= 510);
            Assert.All(tables, table => Assert.Equal(tables[0].Strings.Count, table.Strings.Count));
            var validation = LanguageTableValidator.Validate(tables);
            Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));
        }

        [Fact]
        public void Mod_Ui_Literal_Keys_Exist_In_Every_Packaged_Language()
        {
            var keys = new HashSet<string>(StringComparer.Ordinal) { LanguageChoice.AutoLabelKey };
            foreach (string file in new[] { "NetRunner.cs", "NetRunner.GamepadUi.cs", "NetRunner.GamepadText.cs",
                "OnlineRuntime.cs", "OnlineRuntime.GameplayRules.cs", "VoiceEngine.cs", "ZpixBitmapFont.cs",
                "InariOnlinePlugin.cs", Path.Combine("..", "InariOnline.Steam", "SteamLobbyService.cs"),
                Path.Combine("..", "InariOnline.Core", "GameBuild", "VersionGate.cs"),
                Path.Combine("..", "InariOnline.Core", "GameBuild", "GameBuildFingerprint.cs"),
                Path.Combine("..", "InariOnline.Game", "Coop", "CoopNetGames.cs") })
            {
                string source = File.ReadAllText(Path.Combine(ModSourceDirectory, file));
                var calls = Regex.Matches(source, @"\b(?:Localization\.T|Localized|_localize|CreateError|new\s+LocalizedText)\s*\(\s*""([^""]+)""");
                Assert.NotEmpty(calls);
                keys.UnionWith(calls.Select(call => call.Groups[1].Value));
            }

            var tables = PackagedLocales.Select(locale => LanguageTable.Load(Path.Combine(LanguageDirectory, locale + ".json"))).ToArray();
            foreach (string key in keys.OrderBy(key => key, StringComparer.Ordinal))
            {
                Assert.True(tables[0].Strings.TryGetValue(key, out string reference), $"{tables[0].Locale}: {key}");
                foreach (var table in tables)
                {
                    Assert.True(table.Strings.TryGetValue(key, out string value), $"{table.Locale}: {key}");
                    Assert.NotEqual(key, value);
                    Assert.True(PlaceholderFormatter.HasMatchingTokens(reference, value), $"{table.Locale}: {key}");
                }
            }
        }

        [Fact]
        public void Wire_System_Chat_Templates_Are_Complete_With_The_Declared_Arguments()
        {
            var templates = SystemChatMsg.Templates.Append(new KeyValuePair<string, int>(SystemChatMsg.FallbackKey, 0));
            foreach (string locale in PackagedLocales)
            {
                var table = LanguageTable.Load(Path.Combine(LanguageDirectory, locale + ".json"));
                foreach (var template in templates)
                    AssertTemplateArguments(table, template.Key, template.Value);
                foreach (string key in table.Strings.Keys.Where(key => key.StartsWith("chat.system.", StringComparison.Ordinal)))
                    Assert.True(key == SystemChatMsg.FallbackKey || SystemChatMsg.Templates.ContainsKey(key), key);
            }
        }

        [Fact]
        public void Steam_Lobby_Error_Keys_Match_Their_Arguments()
        {
            string source = File.ReadAllText(Path.Combine(RepositoryRoot, "src", "InariOnline.Steam", "SteamLobbyService.cs"));
            var calls = Regex.Matches(source, @"\b(?:CreateError|_localize|new\s+LocalizedText)\s*\(\s*""([^""]+)""([^)]*)\)");
            Assert.NotEmpty(calls);
            foreach (string locale in PackagedLocales)
            {
                var table = LanguageTable.Load(Path.Combine(LanguageDirectory, locale + ".json"));
                foreach (Match call in calls)
                    AssertTemplateArguments(table, call.Groups[1].Value, call.Groups[2].Value.Count(c => c == ','));
            }
        }

        private static void AssertTemplateArguments(LanguageTable table, string key, int argumentCount)
        {
            Assert.True(table.Strings.TryGetValue(key, out string value), $"{table.Locale}: {key}");
            var tokens = PlaceholderFormatter.GetTokens(value);
            Assert.True(tokens.Count == argumentCount && Enumerable.Range(0, argumentCount).All(index => tokens.Contains(index.ToString())),
                $"{table.Locale}: {key} requires {argumentCount} indexed arguments, got [{string.Join(", ", tokens)}].");
        }

        [Fact]
        public void Host_Notices_Render_In_Each_Clients_Locale_And_History_Follows_Language_Changes()
        {
            using var harness = new SessionHarness(maxPlayers: 3);
            var english = harness.AddClient(1);
            var japanese = harness.AddClient(2);
            var catalog = LoadPackagedCatalog();
            var englishChat = new ChatLog();
            var japaneseChat = new ChatLog();
            string englishLocale = "en-US";
            english.Session.SystemChatReceived += message => englishChat.AddLocalizedSystem(
                () => message.Render((key, args) => catalog.Get(key, englishLocale, args)), 0f);
            japanese.Session.SystemChatReceived += message => japaneseChat.AddLocalizedSystem(
                () => message.Render((key, args) => catalog.Get(key, "ja-JP", args)), 0f);

            const string nickname = "ニア {0} 🦊";
            var notice = new SystemChatMsg { Key = "chat.system.player_joined", Args = new[] { nickname } };
            var packet = notice.Encode();
            int deliveries = 0;
            harness.Network.DropHostPacket = (channel, bytes) =>
            {
                if (bytes[0] == (byte)MsgId.SystemChat)
                {
                    Assert.Equal(PacketChannel.Control, channel);
                    Assert.Equal(packet, bytes);
                    deliveries++;
                }
                return false;
            };
            harness.Host.BroadcastSystemChat(notice);
            harness.Network.DeliverAll();

            Assert.Equal(2, deliveries);
            var englishEntry = Assert.Single(englishChat.GetVisible(0f));
            Assert.Equal($"{nickname} joined the room.", englishEntry.Text);
            Assert.Equal($"{nickname} がルームに参加しました。", Assert.Single(japaneseChat.GetVisible(0f)).Text);
            englishLocale = "ko-KR";
            Assert.Equal($"{nickname} 님이 방에 참가했습니다.", englishEntry.Text);
        }

        [Fact]
        public void Unknown_Or_Mismatched_Wire_Keys_Render_Only_The_Safe_Fallback()
        {
            using var harness = new SessionHarness();
            var guest = harness.AddClient(1);
            var catalog = LoadPackagedCatalog();
            var noTables = new LanguageCatalog();
            var rendered = new List<string>();
            guest.Session.SystemChatReceived += message =>
            {
                rendered.Add(message.Render((key, args) => catalog.Get(key, "zh-CN", args)));
                Assert.Equal("A room system message could not be displayed.", message.Render((key, args) => noTables.Get(key, "zh-CN", args)));
            };

            foreach (var message in new[] {
                new SystemChatMsg { Key = "chat.system.future_notice", Args = new[] { "untrusted text" } },
                new SystemChatMsg { Key = "chat.entry", Args = new[] { "untrusted", "text" } },
                new SystemChatMsg { Key = "chat.system.player_joined" },
            }) guest.Endpoint.InjectFromHost(PacketChannel.Control, message.Encode());

            Assert.Equal(3, rendered.Count);
            Assert.All(rendered, text => Assert.Equal("有一条房间系统消息无法显示。", text));
        }

        [Fact]
        public void NetRunner_Has_No_Hardcoded_Chinese_Ui_Copy()
        {
            // These operands classify legacy runtime messages and are never drawn.
            string[] comparisons =
            {
                "reason.Contains(\"协议\"", "reason.Contains(\"模式\"", "reason.Contains(\"游戏版本\"", "reason.Contains(\"房主\""
            };
            var hardcoded = new List<string>();
            int lineNumber = 0;
            foreach (string sourceLine in File.ReadLines(Path.Combine(ModSourceDirectory, "NetRunner.cs")))
            {
                lineNumber++;
                string line = sourceLine.Trim();
                if (line.StartsWith("//", StringComparison.Ordinal) ||
                    Regex.IsMatch(line, @"\b(InariOnlinePlugin\.Log\??\.Log\w+|CoopLog\.\w+|LogHijackIfNeeded)\(")) continue;

                foreach (string comparison in comparisons) line = line.Replace(comparison, string.Empty, StringComparison.Ordinal);
                foreach (Match literal in Regex.Matches(line, @"""(?:[^""\\]|\\.)*"""))
                {
                    if (Regex.IsMatch(literal.Value, @"[\u3400-\u9FFF]"))
                        hardcoded.Add($"NetRunner.cs:{lineNumber}: {literal.Value}");
                }
            }
            Assert.True(hardcoded.Count == 0, string.Join(Environment.NewLine, hardcoded));
        }

        [Fact]
        public void Cached_System_Message_Renders_In_The_Current_Language()
        {
            var catalog = LoadPackagedCatalog();
            var message = new LocalizedText("session.reconnect_attempt", 3);
            var chat = new ChatLog();
            string locale = "en-US";
            var local = chat.AddLocalizedSystem(() => message.Format(catalog, locale), 0f);
            var received = chat.AddSystem(local.Text, 0f);

            Assert.Equal("Reconnecting (attempt 3)", local.Text);
            locale = "zh-CN";
            Assert.Equal("正在重连（第 3 次）", local.Text);
            Assert.Equal("Reconnecting (attempt 3)", received.Text);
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
            Assert.Equal("ja-JP", catalog.ResolveLocale("auto", "french", "Japanese", available));
            Assert.Equal("zh-CN", catalog.ResolveLocale("auto", "tchinese", "en-US", available));
            Assert.Equal("ja-JP", catalog.ResolveLocale("auto", "new-language", "ja-JP", available));
            Assert.Equal("en-US", catalog.ResolveLocale("auto", "new-language", "unknown", available));
            Assert.Equal("ja-JP", catalog.ResolveLocale("ja", "schinese", "en-US", available));
            Assert.Equal("en-US", catalog.ResolveLocale("fr-FR", "japanese", "ko-KR", available));

            var withTraditional = available.Concat(new[] { "zh-TW" }).ToArray();
            Assert.Equal("zh-TW", catalog.ResolveLocale("auto", "tchinese", "en-US", withTraditional));
        }

        [Fact]
        public void Auto_Uses_The_First_Available_Game_Steam_Or_System_Language()
        {
            var catalog = LoadPackagedCatalog();
            catalog.Register(CreateLanguage("fr-FR", "Français"));
            Assert.Equal("ja-JP", catalog.ResolveLocale("Auto", new[] { "ja", "koreana", "English" }));
            Assert.Equal("fr-FR", catalog.ResolveLocale("Auto", new[] { (string)null, "french", "Korean" }));
            Assert.Equal("fr-FR", catalog.ResolveLocale("Auto", new[] { "fr", "japanese", "Korean" }));
            Assert.Equal("ko-KR", catalog.ResolveLocale("Auto", new[] { "de-DE", "german", "Korean" }));
            Assert.Equal("en-US", catalog.ResolveLocale("Auto", new[] { (string)null, "german", "Unknown" }));
            Assert.Equal("fr-FR", catalog.ResolveLocale("fr-FR", new[] { "ja", "koreana", "English" }));
            Assert.Equal("en-US", catalog.ResolveLocale("de-DE", new[] { "ja", "koreana", "English" }));
        }

        [Fact]
        public void Language_Choices_Include_Auto_And_Discovered_Display_Names()
        {
            var catalog = LoadPackagedCatalog();
            catalog.Register(CreateLanguage("fr-FR", "Français"));
            string locale = "en-US";
            var choices = LanguageChoice.FromCatalog(catalog, () => catalog.GetRaw(LanguageChoice.AutoLabelKey, locale));

            Assert.Equal(new[] { "Auto", "zh-CN", "ja-JP", "ko-KR", "en-US", "fr-FR" }, choices.Select(x => x.Locale));
            Assert.Equal(new[] { "Auto (follow game language)", "简体中文", "日本語", "한국어", "English", "Français" }, choices.Select(x => x.DisplayName));
            locale = "ja-JP";
            Assert.Equal("自動（ゲーム言語に従う）", choices[0].DisplayName);
            Assert.Equal(0, LanguageChoice.SelectedIndex(choices, " auto ", "fr-FR"));
            Assert.Equal(5, LanguageChoice.SelectedIndex(choices, "fr-FR", "fr-FR"));
            Assert.Equal(4, LanguageChoice.SelectedIndex(choices, "de-DE", "en-US"));
            Assert.Single(LanguageChoice.FromCatalog(new LanguageCatalog(), () => "Auto"));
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
            catalog.Register(new LanguageTable(
                new LanguageInfo(1, "zh-CN", "简体中文", "test"),
                new Dictionary<string, string> { ["only.chinese"] = "only Chinese" }));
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
            Assert.All(PackagedLocales, locale => Assert.Contains(languages, info => info.Locale == locale));
            Assert.True(registry.TryGet("ja", out var japanese));
            Assert.Equal("日本語", japanese.DisplayName);
            Assert.True(japanese.StringCount >= 100);
        }

        private static LanguageTable CreateLanguage(string locale, string name) =>
            new LanguageTable(new LanguageInfo(1, locale, name, "test"), new Dictionary<string, string> { ["common.ok"] = name });

        private static LanguageCatalog LoadPackagedCatalog()
        {
            var catalog = LanguageCatalog.LoadFromDirectory(LanguageDirectory, out var reports);
            Assert.All(reports, report => Assert.True(report.Loaded, report.Error));
            Assert.All(PackagedLocales, locale => Assert.Contains(locale, catalog.AvailableLocales));
            return catalog;
        }

        private static string LanguageDirectory => Path.Combine(RepositoryRoot, "assets", "lang");
        private static string ModSourceDirectory => Path.Combine(RepositoryRoot, "src", "InariOnline.Mod");

        private static string RepositoryRoot
        {
            get
            {
                foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
                {
                    for (var directory = new DirectoryInfo(start); directory != null; directory = directory.Parent)
                        if (File.Exists(Path.Combine(directory.FullName, "InariOnline.sln"))) return directory.FullName;
                }
                throw new DirectoryNotFoundException("Could not locate the INARI Online repository root.");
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
