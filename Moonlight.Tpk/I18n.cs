using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Moonlight.Core;

namespace Moonlight.Tpk
{
    /// <summary>
    /// The interface in the TV's language. Texts are written in English in the code, wrapped in T("…"), and looked up in
    /// i18n/&lt;language&gt;.json (embedded in the assembly): a text or a language that is missing stays in English.
    /// Formats use {0}, {1}… as string.Format does. The language comes from the TV (SystemSettings.LocaleLanguage),
    /// unless the Language setting picks one. The log and the detailed statistics stay in English on purpose, so a log
    /// from any TV reads the same. tools/i18n_check.py lists the texts a translation is missing.
    /// </summary>
    static class I18n
    {
        sealed class Lang
        {
            public string Code, Name;
            public Dictionary<string, string> Texts;
        }

        static readonly Dictionary<string, Lang> _all = LoadAll();

        /// <summary>
        /// Languages read from another translation than their own or their base language's: Hong Kong and Macau write
        /// Traditional Chinese (zh-TW), not the Simplified one plain zh is.
        /// </summary>
        static readonly Dictionary<string, string> _aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["zh-HK"] = "zh-TW", ["zh-MO"] = "zh-TW", ["zh-Hant"] = "zh-TW", ["zh-Hant-TW"] = "zh-TW", ["zh-Hant-HK"] = "zh-TW",
            ["zh-CN"] = "zh", ["zh-SG"] = "zh", ["zh-Hans"] = "zh",
        };
        static Dictionary<string, string> _texts = new Dictionary<string, string>();

        /// <summary>The language in use ("en", "es"…).</summary>
        public static string Current { get; private set; } = "en";

        /// <summary>Numbers and dates for the language in use.</summary>
        public static CultureInfo Culture { get; private set; } = CultureInfo.InvariantCulture;

        /// <summary>Every language there is a translation for, English first, as (code, own name).</summary>
        public static IReadOnlyList<(string code, string name)> Languages { get; } =
            new[] { ("en", "English") }.Concat(_all.Values.OrderBy(l => l.Code, StringComparer.Ordinal).Select(l => (l.Code, l.Name))).ToArray();

        public static string T(string text) => text != null && _texts.TryGetValue(text, out var t) && t.Length > 0 ? t : text;

        public static string T(string format, params object[] args)
        {
            string f = T(format);
            try { return string.Format(Culture, f, args); }
            catch (FormatException) { return string.Format(CultureInfo.InvariantCulture, format, args); }   // a broken translation
        }

        /// <summary>The TV's language as the system says it ("es_ES", "pt_BR.UTF-8"…); MOONLIGHT_LANG for tests over SSH.</summary>
        public static string SystemLanguage()
        {
            string forced = Environment.GetEnvironmentVariable("MOONLIGHT_LANG");
            if (!string.IsNullOrEmpty(forced)) return forced;
            try
            {
                string l = Tizen.System.SystemSettings.LocaleLanguage;
                if (!string.IsNullOrEmpty(l)) return l;
            }
            catch (Exception e) { Log.Warn("i18n: system language: " + e.Message); }
            try
            {
                string n = CultureInfo.CurrentUICulture.Name;
                if (!string.IsNullOrEmpty(n)) return n;
            }
            catch { }
            return Environment.GetEnvironmentVariable("LANG") ?? "en";
        }

        /// <summary>
        /// Uses a language: a code from <see cref="Languages"/>, or empty for the TV's. "pt_BR" tries pt-BR and then pt
        /// ("zh_HK" tries zh-HK, zh-TW and zh); one without a translation is English.
        /// </summary>
        public static void Use(string setting)
        {
            string wanted = string.IsNullOrEmpty(setting) ? SystemLanguage() : setting;
            string code = CodeFor(wanted, out string tag);
            _texts = code == "en" ? new Dictionary<string, string>() : _all[code].Texts;
            Current = code;
            Culture = CultureFor(code == "en" ? "en" : tag);
            Log.Info($"i18n: {(string.IsNullOrEmpty(setting) ? "TV language" : "chosen")} \"{wanted}\" -> {code} ({_texts.Count} texts)");
        }

        /// <summary>The translation the TV's language gets ("en" when there is none), for "Automatic (…)".</summary>
        public static string TvLanguage => CodeFor(SystemLanguage(), out _);

        static string CodeFor(string wanted, out string tag)
        {
            tag = (wanted ?? "").Split('.', '@')[0].Replace('_', '-').Trim();
            string alias = _aliases.TryGetValue(tag, out var a) ? a : tag;
            foreach (var candidate in new[] { tag, alias, tag.Split('-')[0] })
            {
                var match = _all.Keys.FirstOrDefault(k => string.Equals(k, candidate, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
            }
            return "en";
        }

        /// <summary>The language's own name, for the Language setting.</summary>
        public static string NameOf(string code) => Languages.FirstOrDefault(l => l.code == code).name ?? code;

        static CultureInfo CultureFor(string tag)
        {
            // Without ICU (invariant globalization) cultures other than the invariant one throw: numbers stay as in English.
            try { return CultureInfo.GetCultureInfo(tag); }
            catch { }
            try { return CultureInfo.GetCultureInfo(tag.Split('-')[0]); }
            catch { return CultureInfo.InvariantCulture; }
        }

        /// <summary>The embedded i18n/*.json files: {"_language": "Español", "English text": "translation", …}.</summary>
        static Dictionary<string, Lang> LoadAll()
        {
            var all = new Dictionary<string, Lang>(StringComparer.OrdinalIgnoreCase);
            var assembly = typeof(I18n).Assembly;
            foreach (string name in assembly.GetManifestResourceNames())
            {
                if (!name.StartsWith("i18n.", StringComparison.Ordinal) || !name.EndsWith(".json", StringComparison.Ordinal)) continue;
                string code = name.Substring(5, name.Length - 10);
                try
                {
                    using var stream = assembly.GetManifestResourceStream(name);
                    var texts = JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? new Dictionary<string, string>();
                    texts.TryGetValue("_language", out var own);
                    all[code] = new Lang { Code = code, Name = own ?? code, Texts = texts };
                }
                catch (Exception e)
                {
                    Log.Warn($"i18n: {name}: {e.Message}");
                }
            }
            return all;
        }
    }
}
