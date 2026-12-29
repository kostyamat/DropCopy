using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace DropCopy.Core
{
    public static class ReportWriter
    {
        public static string StatusName(FileStatus s) => Loc.T("St." + s);

        public static string Reason(FileEntry e)
        {
            var parts = new List<string>();
            if (e.Status == FileStatus.Recovered) parts.Add(Loc.F("Rsn.RecoveredFirst", ErrorCodes.Describe(e.ErrorCode)));
            else if (e.Status == FileStatus.Failed || e.ErrorCode != 0) parts.Add(ErrorCodes.Describe(e.ErrorCode));
            if (!string.IsNullOrEmpty(e.ErrorText) && e.Status != FileStatus.Rescued && e.Status != FileStatus.Recovered) parts.Add(e.ErrorText.Trim());
            if (e.UnreadableBytes > 0) parts.Add(Loc.F("Rsn.Zeros", Fmt.Bytes(e.UnreadableBytes), Fmt.Bytes(e.Size)));
            if (e.RepairedCopy != null) parts.Add(Loc.F("Rsn.Repaired", Path.GetFileName(e.RepairedCopy)));
            if (!string.IsNullOrEmpty(e.Note)) parts.Add(e.Note);
            if (!string.IsNullOrEmpty(e.ConvertError) && e.Status != FileStatus.Failed) parts.Add(Loc.F("Rsn.NotConverted", e.ConvertError));
            if (e.Status == FileStatus.Recovered || e.Status == FileStatus.Rescued) parts.Add(Loc.T("Rsn.SourceKept"));
            return string.Join("; ", parts.Distinct());
        }

        public static bool IsProblem(FileEntry e) =>
            e.Status == FileStatus.Failed || e.Status == FileStatus.Rescued || e.Status == FileStatus.Recovered ||
            e.Status == FileStatus.VerifyFailed || e.Status == FileStatus.Pending || !string.IsNullOrEmpty(e.Note) || !string.IsNullOrEmpty(e.ConvertError);

        public static string Text(JobReport r)
        {
            var sb = new StringBuilder();
            sb.AppendLine(Loc.T("Txt.Header"));
            sb.AppendLine(new string('=', 60));
            var head = new List<KeyValuePair<string, string>>
            {
                Pair("Txt.Mode", Loc.T(r.Mode == CopyMode.Convert ? "Txt.ModeConvert" : r.Mode == CopyMode.Move ? "Txt.ModeMove" : "Txt.ModeCopy")),
                Pair("Txt.Start", r.Started.ToString("G", Loc.Culture)),
                Pair("Txt.End", r.Finished.ToString("G", Loc.Culture) + "  (" + Fmt.Duration(r.Finished - r.Started) + ")"),
                Pair("Txt.To", r.Destination),
            };
            int w = head.Max(h => h.Key.Length) + 2;
            foreach (var h in head) sb.AppendLine(h.Key.PadRight(w) + h.Value);
            sb.AppendLine(Loc.T("Txt.From"));
            foreach (var s in r.Sources) sb.AppendLine("  " + s.Path);
            if (r.Cancelled) sb.AppendLine(Loc.T("Txt.Cancelled"));
            if (r.FatalError != null) sb.AppendLine(Loc.T("Txt.Fatal") + " " + r.FatalError);
            if (r.DeadDrives.Count > 0) sb.AppendLine(Loc.F("Rep.DiskDead", string.Join(", ", r.DeadDrives)));
            if (r.HeldReads > 0) sb.AppendLine(Loc.F("Rep.Held", r.HeldReads));
            if (r.ConvertEngine != null)
            {
                sb.AppendLine(Loc.F("Txt.Converted", Fmt.Count(r.Converted), Fmt.Count(r.ConvertFailed), r.ConvertEngine, ConvertRate(r)));
                foreach (var root in r.ConvertRoots) sb.AppendLine("  " + root);
            }
            sb.AppendLine();

            var rows = new List<string[]>();
            foreach (FileStatus st in Enum.GetValues(typeof(FileStatus)))
            {
                var list = r.Files.Where(f => f.Status == st).ToList();
                if (list.Count > 0) rows.Add(new[] { StatusName(st), Fmt.Count(list.Count), Fmt.Bytes(list.Sum(f => f.Size)) });
            }
            if (r.Mode == CopyMode.Move)
            {
                rows.Add(new[] { Loc.T("Txt.DeletedFromSource"), Fmt.Count(r.Files.Count(f => f.SourceDeleted)), "" });
                rows.Add(new[] { Loc.T("Txt.EmptyDirsRemoved"), Fmt.Count(r.RemovedSourceDirs.Count), "" });
            }
            int c0 = rows.Count == 0 ? 0 : rows.Max(x => x[0].Length) + 2, c1 = rows.Count == 0 ? 0 : rows.Max(x => x[1].Length);
            foreach (var row in rows) sb.AppendLine(row[0].PadRight(c0) + row[1].PadLeft(c1) + "   " + row[2]);

            var problems = r.Files.Where(IsProblem).ToList();
            if (problems.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(Loc.T("Txt.Problems"));
                sb.AppendLine(new string('-', 60));
                foreach (var e in problems)
                {
                    sb.AppendLine($"[{StatusName(e.Status)}] {e.Source}");
                    string reason = Reason(e);
                    if (reason.Length > 0) sb.AppendLine("    " + reason);
                    if (e.BadRanges != null && e.BadRanges.Count > 0)
                        sb.AppendLine("    " + Loc.T("Txt.Zeros") + " " + string.Join(", ", e.BadRanges.Take(50).Select(b => $"{b.Key}+{b.Value}")) +
                                      (e.BadRanges.Count > 50 ? " " + Loc.F("Txt.More", e.BadRanges.Count - 50) : ""));
                }
            }
            Section(sb, "Txt.UnreadableFolders", r.SkippedFolders);
            Section(sb, "Txt.KeptFolders", r.KeptSourceDirs);
            if (r.CommandLine != null)
            {
                sb.AppendLine();
                sb.AppendLine(Loc.T("Txt.Command") + " " + r.CommandLine);
            }
            return sb.ToString();
        }

        public static string ConvertRate(JobReport r) => r.ConvertSeconds > 0 ? (r.Converted / r.ConvertSeconds).ToString("0.0", Loc.Culture) : "—";

        private static KeyValuePair<string, string> Pair(string key, string value) => new KeyValuePair<string, string>(Loc.T(key), value);

        private static void Section(StringBuilder sb, string titleKey, List<string> lines)
        {
            if (lines.Count == 0) return;
            sb.AppendLine();
            sb.AppendLine(Loc.T(titleKey));
            foreach (var l in lines) sb.AppendLine("  " + l);
        }

        public static string Csv(JobReport r)
        {
            var sb = new StringBuilder();
            sb.AppendLine(Loc.T("Csv.Header"));
            foreach (var e in r.Files)
                sb.AppendLine(string.Join(";", StatusName(e.Status), C(e.Source), C(e.Target), e.Size, e.ErrorCode, C(Reason(e)),
                    e.SourceDeleted ? Loc.T("Csv.Yes") : "", C(e.BadRanges == null ? "" : string.Join(" ", e.BadRanges.Select(b => $"{b.Key}+{b.Value}")))));
            return sb.ToString();
        }

        private static string C(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";

        public static void Save(JobReport r, string path)
        {
            var enc = new UTF8Encoding(true); // Excel opens a CSV with BOM in UTF-8
            File.WriteAllText(path, path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? Csv(r) : Text(r), enc);
        }
    }
}
