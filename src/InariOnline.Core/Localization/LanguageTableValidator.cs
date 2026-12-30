using System;
using System.Collections.Generic;
using System.Linq;

namespace InariOnline.Core.Localization
{
    public sealed class LanguageValidationResult
    {
        public bool IsValid => Errors.Count == 0;
        public IReadOnlyList<string> Errors { get; }

        public LanguageValidationResult(IEnumerable<string> errors)
        {
            Errors = (errors ?? Enumerable.Empty<string>()).ToArray();
        }
    }

    public static class LanguageTableValidator
    {
        public static LanguageValidationResult Validate(IReadOnlyCollection<LanguageTable> tables)
        {
            var errors = new List<string>();
            if (tables == null || tables.Count == 0)
            {
                errors.Add("No language tables were provided.");
                return new LanguageValidationResult(errors);
            }

            LanguageTable reference = tables.First();
            var referenceKeys = new HashSet<string>(reference.Strings.Keys, StringComparer.Ordinal);
            foreach (LanguageTable table in tables)
            {
                foreach (string key in referenceKeys)
                {
                    if (!table.Strings.TryGetValue(key, out var value))
                    {
                        errors.Add($"{table.Locale}: missing key '{key}'.");
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(value)) errors.Add($"{table.Locale}: empty value for '{key}'.");
                    string referenceValue = reference.Strings[key];
                    if (!PlaceholderFormatter.HasMatchingTokens(referenceValue, value))
                        errors.Add($"{table.Locale}: placeholder mismatch for '{key}'.");
                }

                foreach (string key in table.Strings.Keys)
                    if (!referenceKeys.Contains(key)) errors.Add($"{table.Locale}: unexpected key '{key}'.");
            }
            return new LanguageValidationResult(errors);
        }
    }
}
