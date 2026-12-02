using System.IO;
using UnityEditor;
using UnityEngine;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// A small status window, under Window &gt; Unity Bridge.
    /// <para>
    /// The bridge is otherwise invisible from inside the Editor, which is a problem for the person whose
    /// Editor it is: they should be able to see that it is listening, see what it is doing, and turn it
    /// off without editing files or hunting through preferences.
    /// </para>
    /// </summary>
    internal sealed class BridgeWindow : EditorWindow
    {
        private Vector2 scroll;

        [MenuItem("Window/Unity Bridge", false, 2200)]
        private static void Open()
        {
            BridgeWindow window = GetWindow<BridgeWindow>();
            window.titleContent = new GUIContent("Unity Bridge");
            window.minSize = new Vector2(360, 260);
            window.Show();
        }

        private void OnEnable()
        {
            EditorApplication.update += Repaint;
        }

        private void OnDisable()
        {
            EditorApplication.update -= Repaint;
        }

        private void OnGUI()
        {
            scroll = EditorGUILayout.BeginScrollView(scroll);

            EditorGUILayout.LabelField("Unity Bridge " + BridgeEnvironment.Version, EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Lets a command line or MCP client drive this Editor. The server listens on loopback only, " +
                "and a client must present the token from Library/UnityBridge/instance.json.",
                MessageType.None);

            EditorGUILayout.Space();

            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUILayout.TextField("Status", BridgeServer.IsRunning
                    ? "listening on 127.0.0.1:" + BridgeServer.Port
                    : "not listening");
                EditorGUILayout.TextField("Commands", BridgeCommandRegistry.All().Count.ToString());
                EditorGUILayout.TextField("Console entries", BridgeConsole.Sequence.ToString());
                EditorGUILayout.TextField("Instance file",
                    BridgeEnvironment.ToProjectRelativePath(BridgeEnvironment.InstanceFilePath));
            }

            EditorGUILayout.Space();

            bool enabled = BridgeSettings.Enabled;
            bool newEnabled = EditorGUILayout.ToggleLeft(
                "Enabled (restart the Editor, or use Restart below, after changing)", enabled);
            if (newEnabled != enabled)
            {
                BridgeSettings.Enabled = newEnabled;
                if (newEnabled) BridgeServer.Start();
                else BridgeServer.Stop();
            }

            bool allowEval = BridgeSettings.AllowScriptEval;
            bool newAllowEval = EditorGUILayout.ToggleLeft("Allow script.eval and script.run", allowEval);
            if (newAllowEval != allowEval) BridgeSettings.AllowScriptEval = newAllowEval;

            bool logLifecycle = BridgeSettings.LogLifecycle;
            bool newLogLifecycle = EditorGUILayout.ToggleLeft("Log to the Console when the server starts",
                logLifecycle);
            if (newLogLifecycle != logLifecycle) BridgeSettings.LogLifecycle = newLogLifecycle;

            EditorGUILayout.Space();

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Restart server")) BridgeServer.Restart();
                if (GUILayout.Button("Clear captured console")) BridgeConsole.Clear();
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Reveal state folder"))
                {
                    BridgeEnvironment.EnsureDirectories();
                    EditorUtility.RevealInFinder(BridgeEnvironment.StateDirectory);
                }

                if (GUILayout.Button("Copy client command")) EditorGUIUtility.systemCopyBuffer = ClientCommand();
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Client", EditorStyles.boldLabel);
            EditorGUILayout.SelectableLabel(ClientCommand(), EditorStyles.textField,
                GUILayout.Height(EditorGUIUtility.singleLineHeight));

            EditorGUILayout.EndScrollView();
        }

        private static string ClientCommand()
        {
            return "python \"" + BridgeEnvironment.LauncherPath + "\" status";
        }
    }
}
