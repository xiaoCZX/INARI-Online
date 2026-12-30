using System;
using System.Collections.Generic;

namespace InariOnline.Core.Localization
{
    public sealed class LocalizedText
    {
        public string Key { get; }
        public object[] Args { get; }
        public IReadOnlyDictionary<string, object> NamedArgs { get; }

        public LocalizedText(string key, params object[] args)
        {
            Key = key ?? string.Empty;
            Args = args ?? Array.Empty<object>();
        }

        public LocalizedText(string key, IReadOnlyDictionary<string, object> namedArgs)
        {
            Key = key ?? string.Empty;
            NamedArgs = namedArgs;
            Args = Array.Empty<object>();
        }

        public string Format(LanguageCatalog catalog, string locale)
        {
            if (catalog == null) return Key;
            return NamedArgs == null ? catalog.Get(Key, locale, Args) : catalog.Get(Key, locale, NamedArgs);
        }

        public override string ToString() => Key;
    }
}
