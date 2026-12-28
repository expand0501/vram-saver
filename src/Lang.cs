using System;
using System.Globalization;

namespace VramSaver
{
    /// <summary>
    /// UI language: English or Russian. Every text the user reads goes through T / F / N with both versions at the call
    /// site, so a missing translation is impossible and each translation sits next to its context.
    /// Data that the program reads back (JSON keys) and encoder output it parses stay untranslated.
    /// </summary>
    static class L
    {
        public static bool Ru;

        public const string En = "en", RuCode = "ru";
        public static string Code { get { return Ru ? RuCode : En; } }

        /// <summary>Russian for Windows set to Russian, Ukrainian, Belarusian or Kazakh; English otherwise.</summary>
        public static bool SystemPrefersRu()
        {
            try
            {
                string l = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
                return l == "ru" || l == "uk" || l == "be" || l == "kk";
            }
            catch { return false; }
        }

        public static string T(string en, string ru) { return Ru ? ru : en; }
        public static string F(string en, string ru, params object[] a) { return string.Format(CultureInfo.InvariantCulture, Ru ? ru : en, a); }

        /// <summary>Count + noun: "1 file" / "5 files", "1 файл" / "2 файла" / "5 файлов".</summary>
        public static string N(long n, string en1, string enMany, string ru1, string ru2, string ru5)
        {
            long a = Math.Abs(n) % 100, b = a % 10;
            return n + " " + (!Ru ? n == 1 ? en1 : enMany : a >= 11 && a <= 14 ? ru5 : b == 1 ? ru1 : b >= 2 && b <= 4 ? ru2 : ru5);
        }

        public static string Textures(long n) { return N(n, "texture", "textures", "текстура", "текстуры", "текстур"); }
    }
}
