using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace DropCopy.Core
{
    /// <summary>
    /// Interface languages. Every language is one "Key = Value" file, Lang\xx.lang, embedded in the exe.
    /// English is the base: a key missing in another language falls back to English.
    /// A file lang\xx.lang next to DropCopy.exe adds a language, or overrides an embedded one, without rebuilding.
    /// </summary>
    public static class Loc
    {
        private static readonly string[] Embedded = { "en", "uk", "es", "ru", "de" };
        private static readonly Dictionary<string, string> CultureOf = new Dictionary<string, string>
        {
            ["en"] = "en-US", ["uk"] = "uk-UA", ["es"] = "es-ES", ["ru"] = "ru-RU", ["de"] = "de-DE",
        };

        private static Dictionary<string, string> _en, _cur;
        public static string Language { get; private set; } = "en";
        public static CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo("en-US");

        /// <summary>Raised after a language switch; the window re-reads its texts.</summary>
        public static event Action Changed;

        public static IReadOnlyDictionary<string, string> Strings { get { Ensure(); return _cur; } }

        private static void Ensure() { if (_cur == null) Load("en"); }

        public static void Load(string code)
        {
            if (!Available().Contains(code)) code = "en";
            _en = Read("en");
            _cur = code == "en" ? _en : Merge(_en, Read(code));
            Language = code;
            try { Culture = CultureInfo.GetCultureInfo(CultureOf.TryGetValue(code, out var c) ? c : code); }
            catch { Culture = CultureInfo.InvariantCulture; }
            Changed?.Invoke();
        }

        public static string T(string key)
        {
            Ensure();
            return _cur.TryGetValue(key, out var v) ? v : key;
        }

        public static bool Has(string key) { Ensure(); return _cur.ContainsKey(key); }

        public static string F(string key, params object[] args)
        {
            try { return string.Format(Culture, T(key), args); }
            catch (FormatException) { return T(key) + " " + string.Join(" ", args); }
        }

        /// <summary>"5 files" / "5 файлів": the form follows the language's plural rule; the text holds {0} for the number.</summary>
        public static string Plural(long n, string baseKey)
        {
            string form = PluralForm(n);
            string text = Has(baseKey + "." + form) ? T(baseKey + "." + form)
                        : Has(baseKey + ".other") ? T(baseKey + ".other") : T(baseKey + ".many");
            // "{0} files": keep the number and the word on one line
            return string.Format(Culture, text.Replace("{0} ", "{0} "), Fmt.Count(n));
        }

        private static string PluralForm(long n)
        {
            n = Math.Abs(n);
            switch (Language)
            {
                case "uk":
                case "ru":
                    long m10 = n % 10, m100 = n % 100;
                    if (m10 == 1 && m100 != 11) return "one";
                    if (m10 >= 2 && m10 <= 4 && (m100 < 12 || m100 > 14)) return "few";
                    return "many";
                default:
                    return n == 1 ? "one" : "other";
            }
        }

        // ------------------------------------------------------------ which language to start with

        /// <summary>The user's choice in the program, else the installer's language, else Windows' language, else English.</summary>
        public static string StartLanguage(string saved)
        {
            var have = Available();
            if (!string.IsNullOrEmpty(saved) && have.Contains(saved)) return saved;
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\DropCopy"))
                    if (k?.GetValue("Language") is string fromSetup && have.Contains(fromSetup)) return fromSetup;
            }
            catch { }
            string os = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            return have.Contains(os) ? os : "en";
        }

        public static List<string> Available()
        {
            var list = Embedded.ToList();
            try
            {
                if (Directory.Exists(ExternalDir))
                    foreach (var f in Directory.GetFiles(ExternalDir, "*.lang"))
                    {
                        string code = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                        if (!list.Contains(code)) list.Add(code);
                    }
            }
            catch { }
            return list;
        }

        /// <summary>Language code and its own name: "uk" → "Українська".</summary>
        public static List<KeyValuePair<string, string>> Names() =>
            Available().Select(c =>
            {
                var d = Read(c);
                return new KeyValuePair<string, string>(c, d.TryGetValue("Lang.Name", out var n) ? n : c);
            }).ToList();

        // ------------------------------------------------------------ reading .lang files

        private static string ExternalDir => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "lang");

        public static Dictionary<string, string> Read(string code)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            var asm = Assembly.GetExecutingAssembly();
            using (var s = asm.GetManifestResourceStream("Lang." + code + ".lang"))
                if (s != null) Parse(new StreamReader(s, Encoding.UTF8).ReadToEnd(), d);
            try
            {
                string ext = Path.Combine(ExternalDir, code + ".lang");
                if (File.Exists(ext)) Parse(File.ReadAllText(ext, Encoding.UTF8), d);
            }
            catch { }
            return d;
        }

        private static void Parse(string text, Dictionary<string, string> into)
        {
            foreach (var raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0 || line.TrimStart().StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string value = line.Substring(eq + 1).Trim().Replace("\\n", "\n");
                into[key] = value;
            }
        }

        private static Dictionary<string, string> Merge(Dictionary<string, string> baseLang, Dictionary<string, string> over)
        {
            var d = new Dictionary<string, string>(baseLang, StringComparer.Ordinal);
            foreach (var kv in over) d[kv.Key] = kv.Value;
            return d;
        }
    }
}
