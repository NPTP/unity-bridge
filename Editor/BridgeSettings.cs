using UnityEditor;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// Per machine bridge settings, in EditorPrefs rather than in the project, so turning the bridge
    /// off is a local choice that never lands in version control.
    /// <para>
    /// EditorPrefs is main thread only, and some commands answer on a connection thread on purpose, so
    /// the values are cached in memory. The cache is filled on load and written through on every change.
    /// </para>
    /// </summary>
    internal static class BridgeSettings
    {
        private const string EnabledKey = "NPTP.UnityBridge.Enabled";
        private const string LogLifecycleKey = "NPTP.UnityBridge.LogLifecycle";
        private const string AllowEvalKey = "NPTP.UnityBridge.AllowScriptEval";

        private static volatile bool enabled = true;
        private static volatile bool logLifecycle;
        private static volatile bool allowScriptEval = true;

        /// <summary>Reads the stored values into the cache. Main thread only; called once per domain load.</summary>
        public static void Capture()
        {
            enabled = EditorPrefs.GetBool(EnabledKey, true);
            logLifecycle = EditorPrefs.GetBool(LogLifecycleKey, false);
            allowScriptEval = EditorPrefs.GetBool(AllowEvalKey, true);
        }

        public static bool Enabled
        {
            get => enabled;
            set
            {
                enabled = value;
                EditorPrefs.SetBool(EnabledKey, value);
            }
        }

        /// <summary>Whether the server logs a line to the console when it starts. Quiet by default.</summary>
        public static bool LogLifecycle
        {
            get => logLifecycle;
            set
            {
                logLifecycle = value;
                EditorPrefs.SetBool(LogLifecycleKey, value);
            }
        }

        /// <summary>
        /// Whether script.eval and script.run are allowed. On by default: arbitrary C# is the escape hatch
        /// that makes everything else reachable, and the server is loopback only and token gated.
        /// </summary>
        public static bool AllowScriptEval
        {
            get => allowScriptEval;
            set
            {
                allowScriptEval = value;
                EditorPrefs.SetBool(AllowEvalKey, value);
            }
        }
    }
}
