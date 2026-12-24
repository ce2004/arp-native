using System;
using System.IO;
using Microsoft.Win32;

namespace Arp
{
    /// <summary>
    /// The per-user list of programs Windows starts at sign in. The registry
    /// entry is the setting itself, so nothing about it is kept in the config
    /// and the two can never disagree.
    /// </summary>
    internal static class Startup
    {
        private const string ValueName = "Audio Recorder Pro";
        private const string DefaultRoot = @"Software\Microsoft\Windows\CurrentVersion";

        /// <summary>Changed only by the self test, to keep it off the real list.</summary>
        internal static string Root = DefaultRoot;

        private static string RunKey => Root + @"\Run";

        // Where Task Manager and Windows Settings record that an entry has been
        // switched off. An odd first byte means off.
        private static string ApprovedKey => Root + @"\Explorer\StartupApproved\Run";

        private static string Command => "\"" + Environment.ProcessPath + "\"";

        public static bool Enabled
        {
            get
            {
                try
                {
                    if (Entry() == null) return false;
                    using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
                    return approved?.GetValue(ValueName) is not byte[] { Length: > 0 } state || (state[0] & 1) == 0;
                }
                catch (Exception e)
                {
                    Log.Warn("Could not read the Windows startup entry: " + e.Message);
                    return false;
                }
            }
        }

        private static string Entry()
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            return run?.GetValue(ValueName) as string;
        }

        /// <summary>Adds or removes the entry. Throws if Windows refuses.</summary>
        public static void Set(bool enabled)
        {
            using (var run = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (enabled) run.SetValue(ValueName, Command);
                else run.DeleteValue(ValueName, false);
            }
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, true);
            approved?.DeleteValue(ValueName, false);
        }

        /// <summary>
        /// Follows the program when its file has been moved or renamed. An entry
        /// that still points at an existing file belongs to another copy.
        /// </summary>
        public static void FollowMove()
        {
            try
            {
                string entry = Entry();
                if (entry == null || File.Exists(entry.Trim('"'))) return;
                using var run = Registry.CurrentUser.CreateSubKey(RunKey);
                run.SetValue(ValueName, Command);
                Log.Info("Windows startup entry updated to " + Command);
            }
            catch (Exception e)
            {
                Log.Warn("Could not update the Windows startup entry: " + e.Message);
            }
        }
    }
}
