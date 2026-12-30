using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace InariOnline.Core.Localization
{
    internal static class LocaleCode
    {
        internal const string English = "en-US";
        internal const string SimplifiedChinese = "zh-CN";
        private const string TraditionalChinese = "zh-TW";

        // Steamworks client API language codes. Most codes identify a language without a region.
        // https://partner.steamgames.com/doc/store/localization/languages
        private static readonly Dictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["arabic"] = "ar",
            ["brazilian"] = "pt-BR",
            ["bulgarian"] = "bg",
            ["chinesesimplified"] = SimplifiedChinese,
            ["chinesetraditional"] = TraditionalChinese,
            ["czech"] = "cs",
            ["danish"] = "da",
            ["dutch"] = "nl",
            ["english"] = "en",
            ["finnish"] = "fi",
            ["french"] = "fr",
            ["german"] = "de",
            ["greek"] = "el",
            ["hungarian"] = "hu",
            ["indonesian"] = "id",
            ["italian"] = "it",
            ["japanese"] = "ja",
            ["korean"] = "ko",
            ["koreana"] = "ko",
            ["latam"] = "es-419",
            ["malay"] = "ms",
            ["norwegian"] = "no",
            ["polish"] = "pl",
            ["portuguese"] = "pt",
            ["romanian"] = "ro",
            ["russian"] = "ru",
            ["schinese"] = SimplifiedChinese,
            ["spanish"] = "es",
            ["swedish"] = "sv",
            ["tchinese"] = TraditionalChinese,
            ["thai"] = "th",
            ["turkish"] = "tr",
            ["ukrainian"] = "uk",
            ["vietnamese"] = "vi"
        };

        private static readonly HashSet<string> KnownGameLanguages = new HashSet<string>(
            Aliases.Values.Select(BaseLanguage), StringComparer.Ordinal);

        private static readonly Dictionary<string, string> PreferredRegions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["en"] = English,
            ["es"] = "es-ES",
            ["ja"] = "ja-JP",
            ["ko"] = "ko-KR",
            ["pt"] = "pt-PT"
        };

        private static readonly Regex Tag = new Regex(
            @"^([a-zA-Z]{2,3})(?:-([a-zA-Z]{4}))?(?:-([a-zA-Z]{2}|[0-9]{3}))?((?:-(?:[a-zA-Z0-9]{5,8}|[0-9][a-zA-Z0-9]{3}))*)$",
            RegexOptions.CultureInvariant);

        internal static string NormalizeTag(string code)
        {
            if (code == null) return null;
            var match = Tag.Match(code.Trim().Replace('_', '-'));
            if (!match.Success) return null;

            string language = match.Groups[1].Value.ToLowerInvariant();
            string script = match.Groups[2].Value;
            string region = match.Groups[3].Value;
            if (script.Length > 0) language += "-" + char.ToUpperInvariant(script[0]) + script.Substring(1).ToLowerInvariant();
            if (region.Length > 0) language += "-" + region.ToUpperInvariant();
            return language + match.Groups[4].Value.ToLowerInvariant();
        }

        internal static string FromLanguageCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return null;
            code = code.Trim();
            return Aliases.TryGetValue(code, out var locale) ? locale : NormalizeTag(code);
        }

        internal static bool IsKnownGameLanguage(string locale) =>
            locale != null && KnownGameLanguages.Contains(BaseLanguage(locale));

        internal static bool IsNeutral(string locale) => locale != null && locale.IndexOf('-') < 0;

        internal static IEnumerable<string> Candidates(string locale)
        {
            if (locale == null) yield break;
            yield return locale;

            string language = BaseLanguage(locale);
            string parent = locale;
            while (parent.Length > language.Length)
            {
                parent = parent.Substring(0, parent.LastIndexOf('-'));
                if (parent == language) break;
                yield return parent;
            }

            if (language == "zh")
            {
                if (locale == "zh-Hant" || locale.StartsWith("zh-Hant-", StringComparison.Ordinal) ||
                    locale == "zh-HK" || locale == "zh-MO")
                    yield return TraditionalChinese;
                if (locale != SimplifiedChinese) yield return SimplifiedChinese;
            }
            else if (locale == language && PreferredRegions.TryGetValue(language, out var region))
            {
                yield return region;
            }

            if (locale != language) yield return language;
        }

        private static string BaseLanguage(string locale)
        {
            int separator = locale.IndexOf('-');
            return separator < 0 ? locale : locale.Substring(0, separator);
        }
    }
}
