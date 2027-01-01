using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;

namespace CopilotSessions
{
    internal static class TerminalJump
    {
        internal const string WindowClass = "CASCADIA_HOSTING_WINDOW_CLASS";
        internal const string NoMatch = "No single Windows Terminal tab shows this session.";
        internal const string Refused = "Windows did not allow switching to the terminal.";
        internal const string Unreadable = "Windows Terminal tabs could not be read. Try again.";
        internal const string SelectTabThere = "Switched to the session's terminal window; select its tab there.";
        internal const string OwnerArgument = "--console-owner";
        private const int RestoreWindow = 9, RootOwner = 3, CloakedAttribute = 14, HelperTimeout = 3000;
        private const int QueryAndWait = 0x101000;
        private const int WaitTimeout = 258;
        private static readonly Condition TabCondition =
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem);

        internal sealed class Terminal
        {
            internal IntPtr Window;
            internal AutomationElement Tab;
        }

        // Selects the session's tab, then has activate switch to its window on the UI thread. Returns
        // footer feedback, or null after switching. UI Automation calls into Windows Terminal, so call
        // this off the UI thread; it throws when a terminal is hung or its tabs cannot be read.
        internal static string Jump(string sessionTitle, int consolePid, string startFileTime, Func<IntPtr, bool> activate)
        {
            IntPtr window = ConsoleTerminal(consolePid, startFileTime);
            if (window == IntPtr.Zero)
            {
                Terminal terminal = Find(sessionTitle);
                if (terminal == null) return NoMatch;
                SelectTab(terminal.Tab);
                return activate(terminal.Window) ? null : Refused;
            }
            if (IsHungAppWindow(window)) throw new TimeoutException("Windows Terminal is not responding.");
            // A window on another virtual desktop is cloaked and exposes its tabs only once shown.
            bool cloaked = IsCloaked(window);
            AutomationElement tab = cloaked ? null : FindTab(window, sessionTitle);
            SelectTab(tab);
            if (!activate(window)) return Refused;
            if (cloaked)
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(1);
                while ((tab = FindTab(window, sessionTitle)) == null && DateTime.UtcNow < deadline) Thread.Sleep(100);
                SelectTab(tab);
            }
            return tab == null ? SelectTabThere : null;
        }

        // Current Copilot CLI versions title the terminal "<session title> - GitHub Copilot". Windows
        // Terminal names each tab after its active pane's title, including tabs that are not selected,
        // so an exact name unique across every tab identifies the session. Windows exposing no tabs to
        // UI Automation, such as those on another virtual desktop, fall back to their caption, which
        // follows the selected tab.
        internal static Terminal Find(string sessionTitle)
        {
            string caption = sessionTitle + " - GitHub Copilot";
            Terminal match = null;
            int matches = 0;
            foreach (IntPtr window in Windows())
            {
                if (IsHungAppWindow(window)) throw new TimeoutException("Windows Terminal is not responding.");
                AutomationElementCollection tabs =
                    AutomationElement.FromHandle(window).FindAll(TreeScope.Descendants, TabCondition);
                foreach (AutomationElement tab in tabs)
                {
                    if (tab.Current.Name != caption) continue;
                    match = new Terminal { Window = window, Tab = tab };
                    matches++;
                }
                if (tabs.Count == 0 && Caption(window, caption.Length + 2) == caption)
                {
                    match = new Terminal { Window = window };
                    matches++;
                }
            }
            return matches == 1 ? match : null;
        }

        private static AutomationElement FindTab(IntPtr window, string sessionTitle)
        {
            if (IsHungAppWindow(window)) throw new TimeoutException("Windows Terminal is not responding.");
            string caption = sessionTitle + " - GitHub Copilot";
            AutomationElement match = null;
            int matches = 0;
            foreach (AutomationElement tab in AutomationElement.FromHandle(window).FindAll(TreeScope.Descendants, TabCondition))
            {
                if (tab.Current.Name != caption) continue;
                match = tab;
                matches++;
            }
            return matches == 1 ? match : null;
        }

        internal static void SelectTab(AutomationElement tab)
        {
            if (tab == null) return;
            var item = (SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern);
            if (!item.Current.IsSelected) item.Select();
        }

        // Windows Terminal owns the pseudo console window of each session it hosts, even on another
        // virtual desktop. Returns that terminal window, or zero to fall back to tab names.
        private static IntPtr ConsoleTerminal(int pid, string startFileTime)
        {
            IntPtr owner;
            try { owner = ConsoleOwner(pid, startFileTime); }
            catch (Win32Exception) { return IntPtr.Zero; }
            catch (InvalidOperationException) { return IntPtr.Zero; }
            var name = new StringBuilder(WindowClass.Length + 2);
            return owner != IntPtr.Zero && GetClassName(owner, name, name.Capacity) > 0 && name.ToString() == WindowClass
                ? owner : IntPtr.Zero;
        }

        // Attaching to a console changes process-wide console state and exposes the attached process to
        // that console's control events, so a short-lived copy of this executable does it.
        internal static IntPtr ConsoleOwner(int pid, string startFileTime)
        {
            long created;
            if (pid <= 0 || !Int64.TryParse(startFileTime, NumberStyles.None, CultureInfo.InvariantCulture, out created) ||
                created <= 0) return IntPtr.Zero;
            var info = new ProcessStartInfo(Assembly.GetEntryAssembly().Location, OwnerArgument + " " +
                pid.ToString(CultureInfo.InvariantCulture) + " " + created.ToString(CultureInfo.InvariantCulture))
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using (Process helper = Process.Start(info))
            {
                if (!helper.WaitForExit(HelperTimeout))
                {
                    try { helper.Kill(); }
                    catch (InvalidOperationException) { }
                    catch (Win32Exception) { }
                    return IntPtr.Zero;
                }
                string output = helper.StandardOutput.ReadToEnd();
                long window;
                return helper.ExitCode == 0 && Regex.IsMatch(output, @"\A[1-9][0-9]{0,18}\z") &&
                    Int64.TryParse(output, NumberStyles.None, CultureInfo.InvariantCulture, out window) &&
                    (IntPtr.Size == 8 || window <= Int32.MaxValue) ? new IntPtr(window) : IntPtr.Zero;
            }
        }

        internal static int ConsoleOwnerMain(string[] args)
        {
            int pid;
            long expected;
            if (args.Length != 3 || args[0] != OwnerArgument ||
                !Int32.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out pid) || pid <= 0 ||
                !Int64.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out expected) || expected <= 0) return 2;
            Stream output = Console.OpenStandardOutput();
            // An open handle keeps the PID from being reused until the lookup completes.
            IntPtr process = OpenProcess(QueryAndWait, false, pid);
            if (process == IntPtr.Zero) return 1;
            IntPtr owner;
            try
            {
                long created, exited, kernel, user;
                if (WaitForSingleObject(process, 0) != WaitTimeout ||
                    !GetProcessTimes(process, out created, out exited, out kernel, out user) || created != expected) return 1;
                // The name at process creation; Copilot CLI updates rename the image file of running processes.
                string name;
                try { using (Process session = Process.GetProcessById(pid)) name = session.ProcessName; }
                catch (ArgumentException) { return 1; }
                if (!String.Equals(name, "copilot", StringComparison.OrdinalIgnoreCase) &&
                    !String.Equals(name, "node", StringComparison.OrdinalIgnoreCase)) return 1;
                FreeConsole();
                if (!AttachConsole(pid)) return 1;
                try { owner = GetAncestor(GetConsoleWindow(), RootOwner); }
                finally { FreeConsole(); }
            }
            finally { CloseHandle(process); }
            if (owner == IntPtr.Zero) return 1;
            byte[] text = Encoding.ASCII.GetBytes(owner.ToInt64().ToString(CultureInfo.InvariantCulture));
            output.Write(text, 0, text.Length);
            output.Flush();
            return 0;
        }

        internal static bool Activate(IntPtr window)
        {
            if (!SetForegroundWindow(window)) return false;
            if (IsIconic(window)) ShowWindowAsync(window, RestoreWindow);
            return true;
        }

        private static bool IsCloaked(IntPtr window)
        {
            int cloaked;
            return DwmGetWindowAttribute(window, CloakedAttribute, out cloaked, sizeof(int)) == 0 && cloaked != 0;
        }

        private static List<IntPtr> Windows()
        {
            var windows = new List<IntPtr>();
            var name = new StringBuilder(WindowClass.Length + 2);
            if (!EnumWindows(delegate(IntPtr window, IntPtr parameter)
            {
                if (GetClassName(window, name, name.Capacity) > 0 && name.ToString() == WindowClass)
                    windows.Add(window);
                return true;
            }, IntPtr.Zero)) throw new InvalidOperationException("Windows could not be enumerated.");
            return windows;
        }

        private static string Caption(IntPtr window, int capacity)
        {
            var text = new StringBuilder(capacity);
            return GetWindowText(window, text, text.Capacity) > 0 ? text.ToString() : "";
        }

        private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr window, StringBuilder text, int capacity);
        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr window, int flags);
        [DllImport("user32.dll")]
        private static extern bool IsHungAppWindow(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr window, int command);
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
        [DllImport("kernel32.dll")]
        private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")]
        private static extern int WaitForSingleObject(IntPtr handle, int milliseconds);
        [DllImport("kernel32.dll")]
        private static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);
        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int pid);
        [DllImport("kernel32.dll")]
        private static extern bool FreeConsole();
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetConsoleWindow();
    }
}
