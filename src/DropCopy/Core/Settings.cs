using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace DropCopy.Core
{
    [DataContract]
    public class Settings
    {
        [DataMember] public JobOptions Options = new JobOptions();
        [DataMember] public List<string> RecentDestinations = new List<string>();
        [DataMember] public bool CheckUpdatesWeekly = true;
        [DataMember] public DateTime LastUpdateCheck;
        [DataMember] public string IgnoredFfmpegVersion;
        [DataMember] public string IgnoredAppVersion;
        [DataMember] public string Language;            // null: installer's choice or the Windows language

        public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DropCopy");
        private static string FilePath => Path.Combine(Folder, "settings.json");

        public static Settings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    using (var fs = File.OpenRead(FilePath))
                    {
                        var s = (Settings)new DataContractJsonSerializer(typeof(Settings)).ReadObject(fs);
                        if (s.Options == null) s.Options = new JobOptions();
                        if (s.RecentDestinations == null) s.RecentDestinations = new List<string>();
                        return s;
                    }
            }
            catch { }
            return new Settings();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                string tmp = FilePath + ".tmp";
                using (var fs = File.Create(tmp))
                    new DataContractJsonSerializer(typeof(Settings)).WriteObject(fs, this);
                if (File.Exists(FilePath)) File.Delete(FilePath);
                File.Move(tmp, FilePath);
            }
            catch { }
        }

        public void RememberDestination(string path)
        {
            RecentDestinations.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            RecentDestinations.Insert(0, path);
            if (RecentDestinations.Count > 6) RecentDestinations.RemoveRange(6, RecentDestinations.Count - 6);
        }
    }
}
