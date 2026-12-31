using System;
using System.IO;
using UnityEngine;

namespace RuntimeWeldPrototype
{
    internal static class RuntimeWeldSettings
    {
        private const string NodeName = "RUNTIME_WELD_SETTINGS";

        private static bool enabled = true;
        private static bool autoReweldAfterDecouple = true;
        private static bool includeDetachedVessels = true;

        internal static bool Enabled
        {
            get { return enabled; }
            set { enabled = value; }
        }

        // In distributed Release builds, the UI only exposes Enable/Disable so
        // stale or partial settings.cfg values can never silently turn off
        // auto-reweld across docking, decoupling, or grappling.
        internal static bool AutoReweldAfterDecouple
        {
#if DEBUG
            get { return autoReweldAfterDecouple; }
            set { autoReweldAfterDecouple = value; }
#else
            get { return enabled; }
            set { autoReweldAfterDecouple = value; }
#endif
        }

        internal static bool IncludeDetachedVessels
        {
#if DEBUG
            get { return includeDetachedVessels; }
            set { includeDetachedVessels = value; }
#else
            get { return enabled; }
            set { includeDetachedVessels = value; }
#endif
        }

        internal static string PluginDataDirectory
        {
            get
            {
                try
                {
                    string location = typeof(RuntimeWeldSettings).Assembly.Location;
                    if (!String.IsNullOrEmpty(location))
                    {
                        string directory = Path.GetDirectoryName(location);
                        if (!String.IsNullOrEmpty(directory))
                        {
                            DirectoryInfo info = new DirectoryInfo(directory);
                            string root = String.Equals(info.Name, "Plugins", StringComparison.OrdinalIgnoreCase) &&
                                          info.Parent != null
                                ? info.Parent.FullName
                                : info.FullName;
                            return Path.Combine(root, "PluginData");
                        }
                    }
                }
                catch
                {
                    // Fall back to default GameData path below.
                }

                return Path.Combine(
                    KSPUtil.ApplicationRootPath,
                    "GameData",
                    "RuntimeWeldPrototype",
                    "PluginData");
            }
        }

        internal static string SettingsPath
        {
            get { return Path.Combine(PluginDataDirectory, "settings.cfg"); }
        }

        internal static void Load()
        {
            // Player-facing defaults: auto-weld eligible craft on load,
            // auto-reweld across staging/docking, include detached vessels.
            enabled = true;
            autoReweldAfterDecouple = true;
            includeDetachedVessels = true;

            try
            {
                if (!File.Exists(SettingsPath))
                {
                    Save();
                    return;
                }

                ConfigNode node = ConfigNode.Load(SettingsPath);
                if (node == null)
                {
                    return;
                }

                ConfigNode settingsNode = node.name == NodeName ||
                                          node.HasValue("enabled") ||
                                          node.HasValue("autoReweldAfterDecouple")
                    ? node
                    : node.GetNode(NodeName);
                if (settingsNode == null)
                {
                    return;
                }

                enabled = ReadBool(settingsNode, "enabled", enabled);
                autoReweldAfterDecouple = ReadBool(
                    settingsNode,
                    "autoReweldAfterDecouple",
                    autoReweldAfterDecouple);
                includeDetachedVessels = ReadBool(
                    settingsNode,
                    "includeDetachedVessels",
                    includeDetachedVessels);
            }
            catch (Exception exception)
            {
                Debug.LogWarning("[RuntimeWeld] Could not load settings: " + exception.Message);
            }
        }

        internal static bool Save()
        {
            try
            {
                string directory = Path.GetDirectoryName(SettingsPath);
                if (!Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                ConfigNode node = new ConfigNode(NodeName);
                node.AddValue("enabled", enabled);
                node.AddValue("autoReweldAfterDecouple", autoReweldAfterDecouple);
                node.AddValue("includeDetachedVessels", includeDetachedVessels);
                node.Save(SettingsPath);
                return true;
            }
            catch (Exception exception)
            {
                Debug.LogWarning("[RuntimeWeld] Could not save settings: " + exception.Message);
                return false;
            }
        }

        private static bool ReadBool(ConfigNode node, string key, bool fallback)
        {
            bool value;
            string raw = node.GetValue(key);
            return raw != null && Boolean.TryParse(raw, out value) ? value : fallback;
        }
    }
}
