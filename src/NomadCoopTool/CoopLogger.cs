using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NomadCoopTool
{
    public static class CoopLogger
    {
        private static readonly object Sync = new object();
        private static readonly List<string> Ring = new List<string>(16);
        private static string _logPath;

        public static string LogPath
        {
            get
            {
                if (_logPath == null)
                {
                    _logPath = Path.Combine(CoopConfig.ToolRoot, "logs", "coop.log");
                }
                return _logPath;
            }
        }

        public static void Init()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                File.AppendAllText(LogPath,
                    $"\n================ NomadCoopTool Session {DateTime.Now:yyyy-MM-dd HH:mm:ss} ================\n",
                    Encoding.UTF8);
            }
            catch { }
        }

        public static void Info(string msg) => Write("INFO", msg);
        public static void Warn(string msg) => Write("WARN", msg);
        public static void Error(string msg) => Write("ERROR", msg);

        public static string[] GetRecentLines()
        {
            lock (Sync)
            {
                return Ring.ToArray();
            }
        }

        private static void Write(string level, string msg)
        {
            string line = $"[{DateTime.Now:HH:mm:ss.fff}] [{level}] {msg}";
            lock (Sync)
            {
                if (Ring.Count >= 12) Ring.RemoveAt(0);
                Ring.Add(line);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                    File.AppendAllText(LogPath, line + "\n", Encoding.UTF8);
                }
                catch { }
            }
        }
    }
}
