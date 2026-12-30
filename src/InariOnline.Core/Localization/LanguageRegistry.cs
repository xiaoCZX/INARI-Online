using System;
using System.Collections.Generic;
using System.Linq;

namespace InariOnline.Core.Localization
{
    public sealed class LanguageFileInfo
    {
        public string Locale { get; }
        public string DisplayName { get; }
        public string Version { get; }
        public int StringCount { get; }

        public LanguageFileInfo(LanguageTable table)
        {
            if (table == null) throw new ArgumentNullException(nameof(table));
            Locale = table.Locale;
            DisplayName = table.Info.DisplayName;
            Version = table.Info.Version;
            StringCount = table.Strings.Count;
        }
    }

    public sealed class LanguageRegistry
    {
        private readonly LanguageCatalog _catalog;

        public LanguageRegistry(LanguageCatalog catalog)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        }

        public IReadOnlyList<LanguageFileInfo> GetLanguages()
        {
            return _catalog.Tables.Select(table => new LanguageFileInfo(table))
                .OrderBy(info => info.Locale, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        public bool TryGet(string locale, out LanguageFileInfo info)
        {
            if (_catalog.TryGetTable(locale, out var table))
            {
                info = new LanguageFileInfo(table);
                return true;
            }
            info = null;
            return false;
        }
    }
}
