using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace InariOnline.Core.Localization
{
    public sealed class LanguageInfo
    {
        public int Schema { get; }
        public string Locale { get; }
        public string DisplayName { get; }
        public string Version { get; }

        public LanguageInfo(int schema, string locale, string displayName, string version)
        {
            Schema = schema;
            Locale = locale;
            DisplayName = displayName;
            Version = version;
        }
    }

    public sealed class LanguageTable
    {
        private const int MaxKeyLength = 128;
        private const int MaxValueLength = 4096;
        private static readonly Regex LocaleFileName = new Regex(@"\A[a-z]{2,3}(?:-[A-Z][a-z]{3})?(?:-[A-Z]{2}|-[0-9]{3})?\z", RegexOptions.CultureInvariant);

        private readonly Dictionary<string, string> _strings;

        public LanguageInfo Info { get; }
        public IReadOnlyDictionary<string, string> Strings => _strings;
        public string Locale => Info.Locale;

        public LanguageTable(LanguageInfo info, IDictionary<string, string> strings)
        {
            if (info == null) throw new ArgumentNullException(nameof(info));
            if (strings == null) throw new ArgumentNullException(nameof(strings));
            Info = info;
            _strings = new Dictionary<string, string>(strings, StringComparer.Ordinal);
        }

        public bool TryGet(string key, out string value)
        {
            if (string.IsNullOrEmpty(key))
            {
                value = null;
                return false;
            }
            return _strings.TryGetValue(key, out value);
        }

        public static LanguageTable Load(string path)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            string json = File.ReadAllText(path, new UTF8Encoding(false, true));
            string fileLocale = Path.GetFileNameWithoutExtension(path);
            return Parse(json, fileLocale, path);
        }

        public static LanguageTable Parse(string json, string expectedLocale = null, string sourceName = null)
        {
            if (string.IsNullOrEmpty(json)) throw new InvalidDataException("Language JSON is empty.");

            int schema = 0;
            string locale = null;
            string displayName = null;
            string version = null;
            Dictionary<string, string> strings = null;
            var reader = new LanguageJsonReader(json);
            reader.ReadObject(name =>
            {
                switch (name)
                {
                    case "schema": schema = reader.ReadPositiveInteger(); break;
                    case "locale": locale = reader.ReadString(); break;
                    case "displayName": displayName = reader.ReadString(); break;
                    case "version": version = reader.ReadString(); break;
                    case "strings": strings = ReadStrings(reader); break;
                    default: throw reader.Error($"Unknown language property '{name}'.");
                }
            });
            reader.ExpectEnd();

            string source = string.IsNullOrEmpty(sourceName) ? "language JSON" : sourceName;
            if (schema != 1) throw new InvalidDataException($"{source}: schema must be 1.");
            string normalizedLocale = LocaleCode.NormalizeTag(locale);
            if (normalizedLocale == null || !LocaleFileName.IsMatch(normalizedLocale))
                throw new InvalidDataException($"{source}: locale '{locale}' is not a valid locale tag.");
            if (!string.IsNullOrEmpty(expectedLocale))
            {
                string normalizedExpected = LocaleCode.NormalizeTag(expectedLocale);
                if (!string.Equals(expectedLocale, normalizedExpected, StringComparison.Ordinal) ||
                    !string.Equals(normalizedExpected, normalizedLocale, StringComparison.Ordinal))
                    throw new InvalidDataException($"{source}: locale '{normalizedLocale}' does not match file name '{expectedLocale}'.");
            }
            RequireText(displayName, "displayName", source, 256);
            RequireText(version, "version", source, 64);
            if (strings == null || strings.Count == 0) throw new InvalidDataException($"{source}: strings must be non-empty.");

            return new LanguageTable(new LanguageInfo(schema, normalizedLocale, displayName, version), strings);
        }

        private static Dictionary<string, string> ReadStrings(LanguageJsonReader reader)
        {
            var strings = new Dictionary<string, string>(StringComparer.Ordinal);
            reader.ReadObject(key =>
            {
                ValidateKey(key);
                if (strings.ContainsKey(key)) throw reader.Error($"Duplicate translation key '{key}'.");
                string value = reader.ReadString();
                RequireText(value, $"strings.{key}", "language JSON", MaxValueLength);
                strings.Add(key, value);
            });
            return strings;
        }

        private static void ValidateKey(string key)
        {
            if (string.IsNullOrEmpty(key)) throw new InvalidDataException("Translation key cannot be empty.");
            if (key.Length > MaxKeyLength) throw new InvalidDataException($"Translation key '{key}' is too long.");
            for (int i = 0; i < key.Length; i++)
                if (char.IsControl(key[i])) throw new InvalidDataException($"Translation key '{key}' contains a control character.");
        }

        private static void RequireText(string value, string field, string source, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException($"{source}: {field} must be non-empty.");
            if (value.Length > maxLength) throw new InvalidDataException($"{source}: {field} is too long.");
            for (int i = 0; i < value.Length; i++)
                if (char.IsControl(value[i]))
                    throw new InvalidDataException($"{source}: {field} contains a control character.");
        }
    }
}
