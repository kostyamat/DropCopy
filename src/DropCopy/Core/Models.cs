using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace DropCopy.Core
{
    public enum CopyMode { Copy, Move, Convert }   // Convert: only RAW photos, developed into the destination

    /// <summary>What to do with a file robocopy could not read.</summary>
    public enum BadFileMode { Skip, Retry, Rescue }

    [DataContract]
    public class JobOptions
    {
        [DataMember] public CopyMode Mode;
        [DataMember] public BadFileMode BadMode;
        [DataMember] public int Retries;             // robocopy /R in Retry mode; sector re-reads in Rescue mode
        [DataMember] public int WaitSeconds;         // robocopy /W
        [DataMember] public int Threads;             // robocopy /MT; one thread once the source turns out damaged
        [DataMember] public int StallSeconds;        // a file the disk does not answer on for this long is skipped
        [DataMember] public bool VerifyHash;         // SHA-256 of source and copy after size and date
        [DataMember] public bool RepairMedia;        // FFmpeg pass over rescued video, audio and photos
        [DataMember] public bool CopyAttributes;     // /COPY:DAT instead of /COPY:DT
        [DataMember] public bool SkipJunctions;      // /XJD
        [DataMember] public bool Unbuffered;         // /J
        [DataMember] public bool RemoveEmptySourceDirs;
        [DataMember] public string ExcludeFiles;     // /XF masks, space separated
        [DataMember] public string ExcludeDirs;      // /XD names, space separated
        [DataMember] public string ExtraArgs;
        [DataMember] public bool ConvertRaw;                       // copy, and turn each RAW into a photo as soon as it is copied
        [DataMember] public Raw.ConvertMethod ConvertMethod;
        [DataMember] public Raw.ConvertFormat ConvertFormat;
        [DataMember] public int ConvertQuality;                    // JPEG 1-100
        [DataMember] public int ConvertLongSide;                   // 0: full size

        public JobOptions() { Defaults(); }

        // settings.json from an older version lacks the newer fields: they start from the same defaults
        [OnDeserializing] private void OnDeserializing(StreamingContext c) { Defaults(); }

        private void Defaults()
        {
            Mode = CopyMode.Copy; BadMode = BadFileMode.Skip;
            Retries = 3; WaitSeconds = 1; Threads = 8; StallSeconds = 60;
            VerifyHash = false; RepairMedia = true; CopyAttributes = true; SkipJunctions = true; Unbuffered = false;
            RemoveEmptySourceDirs = true; ExcludeFiles = ""; ExcludeDirs = ""; ExtraArgs = "";
            ConvertRaw = false; ConvertMethod = Raw.ConvertMethod.Fast; ConvertFormat = Raw.ConvertFormat.Jpeg; ConvertQuality = 92; ConvertLongSide = 0;
        }

        public JobOptions Clone() => (JobOptions)MemberwiseClone();
    }
    public enum FileStatus
    {
        Pending,
        Copied,          // copied and matches by size and date (and hash if asked)
        AlreadyThere,    // identical copy was already at the destination
        Recovered,       // read errors at first, all data read on re-reads
        Rescued,         // copied with unreadable blocks filled with zeros
        Failed,          // not copied
        VerifyFailed,    // copy differs from the source
        Excluded,
    }

    /// <summary>One file of the job, from scan to report.</summary>
    public class FileEntry
    {
        public string Source;
        public string Target;
        public string RelativePath;
        public long Size;
        public DateTime ModifiedUtc;
        public DateTime CreatedUtc;
        public System.IO.FileAttributes Attributes;
        public FileStatus Status;
        public int ErrorCode;
        public string ErrorText;
        public long UnreadableBytes;
        public List<KeyValuePair<long, long>> BadRanges;   // offset, length filled with zeros
        public string RepairedCopy;                      // FFmpeg output, if any
        public string Note;
        public bool SourceDeleted;
        public string ConvertedTo;                       // the photo made from this RAW
        public string ConvertError;
        public CopyUnit Unit;
    }

    /// <summary>One dropped item: a folder (copied with its name) or a loose file.</summary>
    public class SourceItem
    {
        public string Path;
        public bool IsFile;
        public string TargetName;   // folder name created at the destination
        public long Bytes;
        public int Files;
        public bool Scanning;
        public string Error;
    }

    /// <summary>One robocopy run: a whole tree, or a list of files from one folder.</summary>
    public class CopyUnit
    {
        public string SourceDir;
        public string TargetDir;
        public List<string> FileNames;   // null: whole tree with /E
        public SourceItem Item;
        public List<FileEntry> Files = new List<FileEntry>();
        public long BytesToCopy;
        public int ExitCode = -1;
        public string LogPath;
        public readonly System.Threading.ManualResetEventSlim Scanned = new System.Threading.ManualResetEventSlim();   // Files is complete
    }

    public enum Phase { Idle, Scan, Copy, Rescue, Repair, Convert, Verify, DeleteSource, Done }

    /// <summary>What the window shows. The engine writes it, the window reads it four times a second.</summary>
    public class ProgressState
    {
        public volatile Phase Phase;
        public string PhaseText = "";
        public long TotalBytes, DoneBytes;
        public int TotalFiles, DoneFiles;
        public int AlreadyThere;
        public volatile bool Counting;          // the file list is still being made while robocopy copies
        public long EstimateBytes;              // what the window measured before the start, until the count is done
        public int EstimateFiles;
        public int BadFiles;
        public int ConvertTotal, ConvertDone, ConvertFailed;   // RAW photos queued / made / failed, also while copying
        public string CurrentFile = "";
        public string Detail = "";          // "re-reading a damaged spot, 12 s"
        public bool DetailIsWarning;
        public volatile bool Paused;
        public readonly List<string> Events = new List<string>();
        public int EventsVersion;

        public void AddEvent(string text)
        {
            lock (Events)
            {
                Events.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + text);
                if (Events.Count > 500) Events.RemoveAt(0);
                EventsVersion++;
            }
        }
    }

    public class JobReport
    {
        public DateTime Started, Finished;
        public CopyMode Mode;
        public string Destination;
        public List<SourceItem> Sources = new List<SourceItem>();
        public List<FileEntry> Files = new List<FileEntry>();
        public List<string> SkippedFolders = new List<string>();   // folders that could not be listed
        public List<string> RemovedSourceDirs = new List<string>();
        public List<string> KeptSourceDirs = new List<string>();
        public bool Cancelled;
        public string FatalError;
        public string CommandLine;
        public List<string> RobocopyLogs = new List<string>();
        public List<string> DeadDrives = new List<string>();        // drives that stopped answering during the job
        public int HeldReads;                                         // reads Windows still holds on a silent disk
        public string ConvertEngine;                                  // graphics card name, or CPU; null: no conversion
        public int Converted, ConvertFailed;
        public double ConvertSeconds;
        public List<string> ConvertRoots = new List<string>();       // where the converted photos are
    }
}
