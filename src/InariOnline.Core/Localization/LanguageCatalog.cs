using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace InariOnline.Core.Localization
{
    public sealed class LanguageLoadReport
    {
        public string Path { get; }
        public string Locale { get; }
        public bool Loaded => string.IsNullOrEmpty(Error);
        public string Error { get; }

        public LanguageLoadReport(string path, string locale, string error)
        {
            Path = path;
            Locale = locale;
            Error = error;
        }
    }

    public sealed class LanguageCatalog
    {
        private readonly Dictionary<string, LanguageTable> _tables = new Dictionary<string, LanguageTable>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _missing = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly object _gate = new object();

        public Action<string> MissingKeyReporter { get; set; }
        public IReadOnlyCollection<LanguageTable> Tables
        {
            get { lock (_gate) return _tables.Values.ToArray(); }
        }

        public IReadOnlyCollection<string> AvailableLocales
        {
            get { lock (_gate) return _tables.Keys.ToArray(); }
        }

        public static LanguageCatalog LoadFromDirectory(string dir, out IReadOnlyList<LanguageLoadReport> reports)
        {
            var catalog = new LanguageCatalog();
            var result = new List<LanguageLoadReport>();
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                reports = result;
                return catalog;
            }

            foreach (string path in Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string fileLocale = Path.GetFileNameWithoutExtension(path);
                try
                {
                    var table = LanguageTable.Load(path);
                    catalog.Register(table);
                    result.Add(new LanguageLoadReport(path, table.Locale, null));
                }
                catch (Exception ex)
                {
                    result.Add(new LanguageLoadReport(path, fileLocale, ex.Message));
                }
            }
            reports = result;
            return catalog;
        }

        public void Register(LanguageTable table)
        {
            if (table == null) throw new ArgumentNullException(nameof(table));
            lock (_gate) _tables[table.Locale] = table;
        }

        public bool TryGetTable(string locale, out LanguageTable table)
        {
            table = null;
            string normalized = LocaleCode.NormalizeTag(locale);
            if (normalized == null) return false;
            lock (_gate)
            {
                foreach (string candidate in LocaleCode.Candidates(normalized))
                    if (_tables.TryGetValue(candidate, out table)) return true;
                return false;
            }
        }

        public string ResolveLocale(string requestedLocale, string gameLanguageCode, string systemLanguageCode, IEnumerable<string> availableLocales = null) =>
            ResolveLocale(requestedLocale, new[] { gameLanguageCode, systemLanguageCode }, BuildLocaleSet(availableLocales));

        public string ResolveLocale(string requestedLocale, IEnumerable<string> automaticLanguageCodes) =>
            ResolveLocale(requestedLocale, automaticLanguageCodes, BuildLocaleSet(null));

        private static string ResolveLocale(string requestedLocale, IEnumerable<string> automaticLanguageCodes, HashSet<string> available)
        {
            string requested = requestedLocale?.Trim();
            if (!string.IsNullOrEmpty(requested) && !string.Equals(requested, "Auto", StringComparison.OrdinalIgnoreCase))
            {
                string match = FindLanguage(LocaleCode.NormalizeTag(requested), available);
                if (match != null) return match;
            }
            else if (automaticLanguageCodes != null)
            {
                foreach (string code in automaticLanguageCodes)
                {
                    string match = FindLanguage(LocaleCode.FromLanguageCode(code), available);
                    if (match != null) return match;
                }
            }
            return FindAvailable(LocaleCode.English, available) ?? FirstAvailable(available);
        }

        private static string FindLanguage(string locale, HashSet<string> available)
        {
            string match = FindAvailable(locale, available);
            if (match != null || !LocaleCode.IsNeutral(locale)) return match;

            // Steam and Unity often report only the language, e.g. "fr" for fr-FR.
            string prefix = locale + "-";
            return available.Where(tag => tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(tag => tag, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        }

        public string Get(string key, string locale, params object[] args)
        {
            string value = GetRaw(key, locale);
            if (args == null || args.Length == 0) return value;
            return PlaceholderFormatter.Format(value, args, null);
        }

        public string Get(string key, string locale, IReadOnlyDictionary<string, object> namedArgs)
        {
            string value = GetRaw(key, locale);
            return PlaceholderFormatter.Format(value, null, namedArgs);
        }

        public string GetRaw(string key, string locale)
        {
            if (string.IsNullOrEmpty(key)) return string.Empty;
            var available = BuildAvailable(null);
            foreach (string candidate in LocaleCode.Candidates(LocaleCode.NormalizeTag(locale) ?? LocaleCode.English))
            {
                if (!available.TryGetValue(candidate, out var table)) continue;
                if (table.TryGet(key, out var value)) return value;
            }

            string english = FindAvailable(LocaleCode.English, available.Keys);
            if (english != null && available[english].TryGet(key, out var fallback)) return fallback;
            string chinese = FindAvailable(LocaleCode.SimplifiedChinese, available.Keys);
            if (chinese != null && available[chinese].TryGet(key, out fallback)) return fallback;
            ReportMissing(key);
            return key;
        }

        public IReadOnlyDictionary<string, int> GetMissingKeyCounts()
        {
            lock (_gate) return new Dictionary<string, int>(_missing, StringComparer.Ordinal);
        }

        private HashSet<string> BuildLocaleSet(IEnumerable<string> availableLocales)
        {
            lock (_gate)
            {
                if (availableLocales == null) return new HashSet<string>(_tables.Keys, StringComparer.OrdinalIgnoreCase);
                var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string locale in availableLocales)
                {
                    string normalized = LocaleCode.NormalizeTag(locale);
                    if (normalized != null) result.Add(normalized);
                }
                return result;
            }
        }

        private Dictionary<string, LanguageTable> BuildAvailable(IEnumerable<string> availableLocales)
        {
            lock (_gate)
            {
                if (availableLocales == null) return new Dictionary<string, LanguageTable>(_tables, StringComparer.OrdinalIgnoreCase);
                var result = new Dictionary<string, LanguageTable>(StringComparer.OrdinalIgnoreCase);
                foreach (string locale in availableLocales)
                {
                    string normalized = LocaleCode.NormalizeTag(locale);
                    if (normalized != null && _tables.TryGetValue(normalized, out var table)) result[normalized] = table;
                }
                return result;
            }
        }

        private static string FindAvailable(string requested, ICollection<string> available)
        {
            foreach (string candidate in LocaleCode.Candidates(requested))
                if (candidate != null && available.Contains(candidate)) return candidate;
            return null;
        }

        private static string FirstAvailable(ICollection<string> available) =>
            available.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).FirstOrDefault();

        private void ReportMissing(string key)
        {
            bool report;
            lock (_gate)
            {
                _missing.TryGetValue(key, out var count);
                _missing[key] = count + 1;
                report = count == 0;
            }
            if (report)
            {
                try { MissingKeyReporter?.Invoke(key); } catch { }
            }
        }
    }
}
