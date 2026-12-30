using System;
using System.Collections.Generic;
using System.Linq;
using InariOnline.Core.Localization;

namespace InariOnline.Mod
{
    public sealed class LanguageChoice
    {
        internal const string Auto = "Auto";
        private static readonly string[] SeedOrder = { "zh-CN", "ja-JP", "ko-KR", "en-US" };

        public string Locale { get; }
        public string DisplayName { get; }

        private LanguageChoice(string locale, string displayName)
        {
            Locale = locale;
            DisplayName = displayName;
        }

        internal static bool IsAuto(string value) =>
            string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), Auto, StringComparison.OrdinalIgnoreCase);

        internal static IReadOnlyList<LanguageChoice> FromCatalog(LanguageCatalog catalog, string autoLabel)
        {
            var choices = new List<LanguageChoice> { new LanguageChoice(Auto, autoLabel) };
            var languages = new LanguageRegistry(catalog).GetLanguages();
            foreach (var language in languages.OrderBy(language => DisplayOrder(language.Locale)))
                choices.Add(new LanguageChoice(language.Locale, language.DisplayName));
            return choices.AsReadOnly();
        }

        private static int DisplayOrder(string locale)
        {
            int index = Array.IndexOf(SeedOrder, locale);
            return index < 0 ? SeedOrder.Length : index;
        }

        internal static int SelectedIndex(IReadOnlyList<LanguageChoice> choices, string requested, string currentLocale)
        {
            if (IsAuto(requested)) return 0;
            for (int i = 1; i < choices.Count; i++)
                if (string.Equals(choices[i].Locale, currentLocale, StringComparison.OrdinalIgnoreCase)) return i;
            return 0;
        }
    }
}
