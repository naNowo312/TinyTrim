// "Trim in TinyTrim" in Explorer's right-click menu. Stored per user, so no admin rights are needed.
using System;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace TinyTrim
{
    static class RightClickMenu
    {
        // .ts is left out on purpose: it is also the extension of TypeScript source files.
        static readonly string[] Exts = { ".mp4", ".mov", ".m4v", ".mkv", ".webm", ".avi", ".wmv", ".mts", ".m2ts", ".mpg", ".mpeg", ".flv", ".3gp", ".vob", ".ogv" };

        static string Shell(string ext) { return @"Software\Classes\SystemFileAssociations\" + ext + @"\shell"; }
        static string Exe { get { return Assembly.GetExecutingAssembly().Location; } }
        static string Command { get { return "\"" + Exe + "\" \"%1\""; } }

        static string Registered
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(Shell(Exts[0]) + @"\TinyTrim\command"))
                    return k == null ? null : k.GetValue(null) as string;
            }
        }

        public static bool IsOn { get { return Registered != null; } }

        public static void Set(bool on)
        {
            foreach (var ext in Exts)
            {
                if (on)
                {
                    using (var k = Registry.CurrentUser.CreateSubKey(Shell(ext) + @"\TinyTrim"))
                    {
                        k.SetValue(null, "Trim in TinyTrim");
                        k.SetValue("Icon", "\"" + Exe + "\"");
                        k.SetValue("MultiSelectModel", "Single");    // one video at a time
                        using (var c = k.CreateSubKey("command")) c.SetValue(null, Command);
                    }
                }
                else
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(Shell(ext), true))
                        if (k != null) k.DeleteSubKeyTree("TinyTrim", false);
                }
            }
            SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);    // tell Explorer right away
        }

        /// <summary>If TinyTrim.exe was moved, points the menu at its new place the next time it starts.</summary>
        public static void FollowExe()
        {
            try { if (IsOn && Registered != Command) Set(true); }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
        }

        [DllImport("shell32.dll")] static extern void SHChangeNotify(int eventId, int flags, IntPtr item1, IntPtr item2);
    }
}
