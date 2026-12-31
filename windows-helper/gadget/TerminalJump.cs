using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace CopilotSessions
{
    internal static class TerminalJump
    {
        internal const string WindowClass = "CASCADIA_HOSTING_WINDOW_CLASS";
        internal const string NoMatch = "No single Windows Terminal tab shows this session.";
        internal const string Refused = "Windows did not allow switching to the terminal.";
        internal const string Unreadable = "Windows Terminal tabs could not be read. Try again.";
        private const int RestoreWindow = 9;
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
        internal static string Jump(string sessionTitle, Func<IntPtr, bool> activate)
        {
            Terminal terminal = Find(sessionTitle);
            if (terminal == null) return NoMatch;
            SelectTab(terminal.Tab);
            return activate(terminal.Window) ? null : Refused;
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

        internal static void SelectTab(AutomationElement tab)
        {
            if (tab == null) return;
            var item = (SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern);
            if (!item.Current.IsSelected) item.Select();
        }

        internal static bool Activate(IntPtr window)
        {
            if (!SetForegroundWindow(window)) return false;
            if (IsIconic(window)) ShowWindowAsync(window, RestoreWindow);
            return true;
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
        private static extern bool IsHungAppWindow(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr window, int command);
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);
    }
}
