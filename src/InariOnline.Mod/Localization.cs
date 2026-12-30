using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using InariOnline.Core.Localization;
using Steamworks;
using UnityEngine;
using UnityEngine.Localization.Settings;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace InariOnline.Mod
{
    public static class Localization
    {
        private static LanguageCatalog _catalog = new LanguageCatalog();
        private static string _appliedRequest;
        private static float _nextAutoRefresh;
        private static bool _gameLanguageWarning;
        private static bool _steamLanguageWarning;

        public static string CurrentLocale { get; private set; } = "en-US";
        public static string AutoLabel => T(LanguageChoice.AutoLabelKey);
        public static IReadOnlyList<LanguageChoice> Languages { get; private set; } = LanguageChoice.FromCatalog(_catalog, () => AutoLabel);
        private static string RequestedLanguage => InariOnlinePlugin.Cfg?.Language.Value?.Trim() ?? LanguageChoice.Auto;
        internal static int SelectedIndex => LanguageChoice.SelectedIndex(Languages, RequestedLanguage, CurrentLocale);

        public static string T(string key) => _catalog.GetRaw(key, CurrentLocale);
        public static string T(string key, params object[] args) => _catalog.Get(key, CurrentLocale, args);
        public static string T(string key, IReadOnlyDictionary<string, object> args) => _catalog.Get(key, CurrentLocale, args);
        public static string Format(LocalizedText text) => text?.Format(_catalog, CurrentLocale) ?? string.Empty;

        public static void Reload()
        {
            string assemblyDir = Path.GetDirectoryName(typeof(Localization).Assembly.Location) ?? Paths.PluginPath;
            string primaryDir = Path.Combine(assemblyDir, "lang");
            string compatibilityDir = Path.Combine(Paths.PluginPath, "InariOnline", "lang");
            var catalog = LoadDirectory(primaryDir, optional: false);
            if (!string.Equals(Path.GetFullPath(primaryDir), Path.GetFullPath(compatibilityDir), StringComparison.OrdinalIgnoreCase))
            {
                var existingLocales = new HashSet<string>(catalog.AvailableLocales, StringComparer.OrdinalIgnoreCase);
                var compatibility = LoadDirectory(compatibilityDir, optional: existingLocales.Count > 0);
                foreach (var table in compatibility.Tables)
                    if (existingLocales.Add(table.Locale)) catalog.Register(table);
            }

            catalog.MissingKeyReporter = key => InariOnlinePlugin.Log?.LogWarning($"[I18N] 缺少翻译键 {key}");
            _catalog = catalog;
            Languages = LanguageChoice.FromCatalog(catalog, () => AutoLabel);
            InariOnlinePlugin.Log?.LogInfo($"[I18N] 可用语言：{string.Join(", ", catalog.AvailableLocales)}");
            ApplyLanguage();
        }

        private static LanguageCatalog LoadDirectory(string directory, bool optional)
        {
            try
            {
                var catalog = LanguageCatalog.LoadFromDirectory(directory, out var reports);
                if (!optional && reports.Count == 0)
                    InariOnlinePlugin.Log?.LogWarning($"[I18N] 语言目录缺失、不可读或没有 JSON：{directory}");
                foreach (var report in reports)
                    if (!report.Loaded) InariOnlinePlugin.Log?.LogWarning($"[I18N] 跳过语言文件 {report.Path}：{report.Error}");
                return catalog;
            }
            catch (Exception ex)
            {
                InariOnlinePlugin.Log?.LogWarning($"[I18N] 无法读取语言目录 {directory}：{ex.Message}");
                return new LanguageCatalog();
            }
        }

        public static void ApplyLanguage()
        {
            string requested = RequestedLanguage;
            string[] preferences = null;
            if (LanguageChoice.IsAuto(requested))
            {
                preferences = new[] { ReadGameLanguage(), ReadSteamLanguage(), Application.systemLanguage.ToString() };
                _nextAutoRefresh = Time.unscaledTime + 1f;
            }
            string locale = _catalog.ResolveLocale(requested, preferences) ?? "en-US";
            if (requested == _appliedRequest && locale == CurrentLocale) return;
            _appliedRequest = requested;
            CurrentLocale = locale;
            string font = FontPolicy.PrefersBitmap(locale) ? "Zpix + 系统字体回退" : "系统字体";
            InariOnlinePlugin.Log?.LogInfo($"[I18N] {requested} → {locale} | {font}");
        }

        internal static void Poll()
        {
            string requested = RequestedLanguage;
            if (requested != _appliedRequest || (LanguageChoice.IsAuto(requested) && Time.unscaledTime >= _nextAutoRefresh))
                ApplyLanguage();
        }

        private static string ReadGameLanguage()
        {
            try
            {
                if (!LocalizationSettings.HasSettings) return null;
                var locale = LocalizationSettings.SelectedLocaleAsync;
                return locale.IsValid() && locale.IsDone && locale.Status == AsyncOperationStatus.Succeeded
                    ? locale.Result?.Identifier.Code : null;
            }
            catch (Exception ex)
            {
                if (!_gameLanguageWarning) InariOnlinePlugin.Log?.LogWarning($"[I18N] 无法读取游戏语言：{ex.Message}");
                _gameLanguageWarning = true;
                return null;
            }
        }

        private static string ReadSteamLanguage()
        {
            if (!OnlineRuntime.Attached) return null;
            try { return SteamApps.GetCurrentGameLanguage(); }
            catch (Exception ex)
            {
                if (!_steamLanguageWarning) InariOnlinePlugin.Log?.LogWarning($"[I18N] 无法读取 Steam 游戏语言：{ex.Message}");
                _steamLanguageWarning = true;
                return null;
            }
        }
    }
}
