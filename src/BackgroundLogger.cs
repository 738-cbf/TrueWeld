using System;
using System.IO;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    internal static class BackgroundLogger
    {
        private const long MaxLogBytes = 2L * 1024L * 1024L;
        private static readonly object Sync = new object();

        internal static string LogPath
        {
            get { return Path.Combine(RuntimeWeldSettings.PluginDataDirectory, "trueweld-session.log"); }
        }

        private static string PreviousLogPath
        {
            get { return Path.Combine(RuntimeWeldSettings.PluginDataDirectory, "trueweld-session.prev.log"); }
        }

        internal static void Log(string category, string message)
        {
            try
            {
                lock (Sync)
                {
                    string directory = RuntimeWeldSettings.PluginDataDirectory;
                    if (!Directory.Exists(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    string path = LogPath;
                    if (File.Exists(path))
                    {
                        FileInfo info = new FileInfo(path);
                        if (info.Length >= MaxLogBytes)
                        {
                            string prev = PreviousLogPath;
                            if (File.Exists(prev))
                            {
                                File.Delete(prev);
                            }

                            File.Move(path, prev);
                        }
                    }

                    string line = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") +
                                  " [" + (category ?? "INFO") + "] " +
                                  (message ?? String.Empty) + Environment.NewLine;
                    File.AppendAllText(path, line);
                }
            }
            catch
            {
                // Background diagnostics must never disrupt flight.
            }
        }
    }
}
