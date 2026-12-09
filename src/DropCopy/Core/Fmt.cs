using System;

namespace DropCopy.Core
{
    /// <summary>Sizes, counts, speeds and durations in the interface language: "212,4 ГБ", "212.4 GB", "11 623", "11,623".</summary>
    public static class Fmt
    {
        public static string Bytes(long b)
        {
            string[] units = { "Unit.B", "Unit.KB", "Unit.MB", "Unit.GB", "Unit.TB" };
            double v = b; int i = 0;
            while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
            var c = Loc.Culture;
            string num = i == 0 ? v.ToString("0", c) : v < 10 ? v.ToString("0.00", c) : v < 100 ? v.ToString("0.0", c) : v.ToString("0", c);
            return num + " " + Loc.T(units[i]);
        }

        public static string Count(long n) => n.ToString("N0", Loc.Culture);

        public static string Speed(double bytesPerSecond) => bytesPerSecond <= 0 ? "—" : Loc.F("Unit.PerSec", Bytes((long)bytesPerSecond));

        public static string Duration(TimeSpan t)
        {
            if (t.TotalSeconds < 1) return Loc.T("Dur.LessSec");
            if (t.TotalMinutes < 1) return Loc.F("Dur.S", (int)t.TotalSeconds);
            if (t.TotalHours < 1) return Loc.F("Dur.MS", (int)t.TotalMinutes, t.Seconds);
            if (t.TotalDays < 1) return Loc.F("Dur.HM", (int)t.TotalHours, t.Minutes);
            return Loc.F("Dur.DH", (int)t.TotalDays, t.Hours);
        }

        public static string Files(long n) => Loc.Plural(n, "File");
    }
}
