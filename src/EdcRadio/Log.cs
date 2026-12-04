using System;
using System.Globalization;
using System.IO;

namespace EdcRadio
{
    internal static class Log
    {
        private const long Most = 256 * 1024;
        private static readonly object Gate = new object();

        public static bool Enabled;

        public static string FilePath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EdcRadio", "log.txt");

        public static void Write(string line)
        {
            if (!Enabled) return;
            lock (Gate)
            {
                try
                {
                    string path = FilePath;
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > Most) File.Move(path, Path.ChangeExtension(path, ".old.txt"), true);
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + line + Environment.NewLine);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is NotSupportedException || e is System.Security.SecurityException)
                {
                }
            }
        }

        public static string Describe(Exception e) =>
            e == null ? "no error" : e.GetType().Name + " 0x" + e.HResult.ToString("X8", CultureInfo.InvariantCulture) + ": " + e.Message.Trim();
    }
}
