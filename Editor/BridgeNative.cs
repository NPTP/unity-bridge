using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// The small amount of platform specific work the bridge needs.
    /// <para>
    /// An unfocused Editor ticks its update loop slowly and renders the Game view lazily, so a client
    /// verifying a running game needs a way to put the Editor in front. Unity has no API for that: the
    /// window belongs to the OS, not to the Editor's own window system.
    /// </para>
    /// </summary>
    internal static class BridgeNative
    {
        private const int ShowRestore = 9;

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);

        [DllImport("user32.dll")]
        private static extern void SwitchToThisWindow(IntPtr window, bool altTab);

        public static bool IsWindows =>
            Application.platform == RuntimePlatform.WindowsEditor;

        public static bool TryFocusEditorWindow(out string error)
        {
            error = null;

            if (!IsWindows)
            {
                error = "Focusing the Editor window is only implemented on Windows. Focus it by hand, or " +
                        "use the platform's own window manager.";
                return false;
            }

            try
            {
                IntPtr window = Process.GetCurrentProcess().MainWindowHandle;
                if (window == IntPtr.Zero)
                {
                    error = "The Editor process reports no main window handle.";
                    return false;
                }

                if (IsIconic(window)) ShowWindow(window, ShowRestore);

                if (SetForegroundWindow(window)) return true;

                // Windows refuses a foreground change from a process that does not already own the
                // foreground. This path is the usual way round it.
                SwitchToThisWindow(window, true);
                return true;
            }
            catch (Exception exception)
            {
                error = exception.GetType().Name + ": " + exception.Message;
                return false;
            }
        }
    }
}
