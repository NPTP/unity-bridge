using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
#if !UNITY_2021_2_OR_NEWER
// PrefabStage and PrefabStageUtility left the Experimental namespace in 2021.2.
using UnityEditor.Experimental.SceneManagement;
#endif
using UnityEngine;
using UnityEngine.SceneManagement;

namespace NPTP.UnityBridge.Commands
{
    /// <summary>Commands about the bridge itself, the Editor's state, and the console.</summary>
    internal static class BridgeCoreCommands
    {
        /// <summary>
        /// Regenerated on every domain load. A client compares it across calls to tell whether the Editor
        /// reloaded underneath it, which matters because reloading discards everything in memory.
        /// </summary>
        private static readonly string domainId = Guid.NewGuid().ToString("N").Substring(0, 12);

        // ------------------------------------------------------------------- bridge

        [BridgeCommand("bridge.ping", MainThread = false,
            Summary = "Confirm the bridge is reachable. Answers without the Editor main thread, so it " +
                      "succeeds even while the Editor is busy.")]
        public static Json Ping(Json args)
        {
            return Json.Object()
                .Set("pong", true)
                .Set("bridgeVersion", BridgeEnvironment.Version)
                .Set("domainId", domainId)
                .Set("projectPath", BridgeEnvironment.ProjectRoot)
                .Set("projectName", BridgeEnvironment.ProjectName)
                .Set("unityVersion", BridgeEnvironment.UnityVersion)
                .Set("pid", BridgeEnvironment.ProcessId)
                .Set("server", BridgeServer.DescribeServer());
        }

        [BridgeCommand("bridge.commands", MainThread = false,
            Summary = "List every command this Editor exposes, with its arguments.")]
        [BridgeArg("filter", Summary = "Only commands whose name contains this text.")]
        [BridgeArg("group", Summary = "Only commands in this group, for example 'scene'.")]
        public static Json ListCommands(Json args)
        {
            string filter = args["filter"].AsString();
            string group = args["group"].AsString();

            Json items = Json.Array();
            var groups = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (BridgeCommandRegistry.Entry entry in BridgeCommandRegistry.All())
            {
                string entryGroup = entry.Name.Contains(".")
                    ? entry.Name.Substring(0, entry.Name.IndexOf('.'))
                    : string.Empty;
                groups.Add(entryGroup);

                if (!string.IsNullOrEmpty(group) &&
                    !string.Equals(entryGroup, group, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrEmpty(filter) &&
                    entry.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    (entry.Summary ?? string.Empty).IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                items.Add(entry.Describe());
            }

            return Json.Object()
                .Set("commands", items)
                .Set("count", items.Count)
                .Set("groups", Json.FromStrings(groups));
        }

        [BridgeCommand("bridge.restart", Mutating = true,
            Summary = "Restart the command server. Rarely needed: it restarts itself after every reload.")]
        public static Json Restart(Json args)
        {
            EditorApplication.delayCall += BridgeServer.Restart;
            return Json.Object().Set("restarting", true);
        }

        // ------------------------------------------------------------------- editor

        [BridgeCommand("editor.status", Summary = "The Editor's current state: version, play mode, " +
                                                  "compile and import activity, open scenes and selection.")]
        public static Json Status(Json args)
        {
            Json scenes = Json.Array();
            foreach (Scene scene in BridgeObjects.LoadedScenes())
            {
                scenes.Add(Json.Object()
                    .Set("name", scene.name)
                    .Set("path", scene.path)
                    .Set("isDirty", scene.isDirty)
                    .Set("isLoaded", scene.isLoaded)
                    .Set("rootCount", scene.rootCount)
                    .Set("isActive", scene == SceneManager.GetActiveScene()));
            }

            Json selection = Json.Array();
            foreach (UnityEngine.Object selected in Selection.objects)
            {
                if (selected != null) selection.Add(BridgeValues.DescribeObject(selected));
            }

            var prefabStage = PrefabStageUtility.GetCurrentPrefabStage();

            return Json.Object()
                .Set("unityVersion", BridgeEnvironment.UnityVersion)
                .Set("bridgeVersion", BridgeEnvironment.Version)
                .Set("domainId", domainId)
                .Set("projectPath", BridgeEnvironment.ProjectRoot)
                .Set("projectName", BridgeEnvironment.ProjectName)
                .Set("state", DescribeState())
                .Set("isPlaying", EditorApplication.isPlaying)
                .Set("isPaused", EditorApplication.isPaused)
                .Set("isPlayingOrWillChangePlaymode", EditorApplication.isPlayingOrWillChangePlaymode)
                .Set("isCompiling", EditorApplication.isCompiling)
                .Set("isUpdating", EditorApplication.isUpdating)
                .Set("isApplicationActive", IsApplicationActive())
                .Set("timeSinceStartup", Math.Round(EditorApplication.timeSinceStartup, 1))
                .Set("activeBuildTarget", EditorUserBuildSettings.activeBuildTarget.ToString())
                .Set("activeBuildTargetGroup", EditorUserBuildSettings.selectedBuildTargetGroup.ToString())
                .Set("scenes", scenes)
                .Set("activeScene", SceneManager.GetActiveScene().path)
                .Set("prefabStage", prefabStage == null ? Json.Null : Json.Object()
                    .Set("assetPath", prefabStage.assetPath)
                    .Set("root", prefabStage.prefabContentsRoot == null
                        ? null
                        : prefabStage.prefabContentsRoot.name))
                .Set("selection", selection)
                .Set("consoleSequence", BridgeConsole.Sequence)
                .Set("consoleSession", BridgeConsole.SessionId)
                .Set("server", BridgeServer.DescribeServer());
        }

        private static string DescribeState()
        {
            if (EditorApplication.isCompiling) return "compiling";
            if (EditorApplication.isUpdating) return "importing";
            if (EditorApplication.isPaused) return "paused";
            if (EditorApplication.isPlaying) return "playing";
            if (EditorApplication.isPlayingOrWillChangePlaymode) return "enteringPlayMode";
            return "ready";
        }

        private static bool IsApplicationActive()
        {
            try
            {
                return UnityEditorInternal.InternalEditorUtility.isApplicationActive;
            }
            catch
            {
                return true;
            }
        }

        [BridgeCommand("editor.refresh", Mutating = true,
            Summary = "Refresh the asset database, picking up files changed outside the Editor. Returns " +
                      "as soon as the refresh is requested; poll editor.status until state is 'ready'.")]
        [BridgeArg("synchronous", Type = "boolean", Default = "true",
            Summary = "Import synchronously, so the command only returns once the import is done.")]
        public static Json Refresh(Json args)
        {
            bool synchronous = args["synchronous"].AsBool(true);
            AssetDatabase.Refresh(synchronous
                ? ImportAssetOptions.ForceSynchronousImport
                : ImportAssetOptions.Default);
            return Json.Object()
                .Set("refreshed", true)
                .Set("synchronous", synchronous)
                .Set("state", DescribeState());
        }

        [BridgeCommand("editor.recompile", Mutating = true,
            Summary = "Force a full recompile of the project's scripts. Returns immediately: poll " +
                      "editor.status until state is 'ready', then read console.read for errors. To " +
                      "merely pick up changed files, use editor.refresh, which compiles what changed.")]
        public static Json Recompile(Json args)
        {
            long sequence = BridgeConsole.Sequence;
            // Deliberately no AssetDatabase.Refresh here. A refresh starts its own import-driven
            // build, and requesting compilation in the same frame interrupts it, which Unity reports
            // as "Internal build system error. Backend exited with code 1".
            CompilationPipeline.RequestScriptCompilation();
            return Json.Object()
                .Set("requested", true)
                .Set("consoleSequenceBefore", sequence)
                .Set("note", "The Editor reloads its domain when compilation finishes, which drops open " +
                             "connections. Reconnect and poll editor.status.");
        }

        [BridgeCommand("editor.save", Mutating = true,
            Summary = "Save dirty assets and, when asked, the open scenes. Saving scenes writes every dirty " +
                      "open scene, not a chosen one, so the reply names them.")]
        [BridgeArg("scenes", Type = "boolean", Default = "false",
            Summary = "Also save the open scenes. Off by default, because it rewrites whatever the Editor " +
                      "happens to be holding.")]
        public static Json Save(Json args)
        {
            Json dirtyScenes = Json.Array();
            for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
            {
                UnityEngine.SceneManagement.Scene scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                if (scene.isDirty) dirtyScenes.Add(Json.String(string.IsNullOrEmpty(scene.path) ? scene.name : scene.path));
            }

            bool requested = args["scenes"].AsBool(false);
            bool savedScenes = requested && UnityEditor.SceneManagement.EditorSceneManager.SaveOpenScenes();

            AssetDatabase.SaveAssets();

            Json result = Json.Object()
                .Set("savedAssets", true)
                .Set("savedScenes", savedScenes)
                .Set("dirtyScenes", dirtyScenes);

            if (!requested && dirtyScenes.Count > 0)
                result.Set("note", "Those scenes are still unsaved: pass scenes=true to write them.");

            return result;
        }

        [BridgeCommand("editor.playmode", Mutating = true,
            Summary = "Enter, leave, pause, resume or step Play mode.")]
        [BridgeArg("action", Required = true,
            Summary = "One of start, stop, toggle, pause, unpause, step.")]
        public static Json PlayMode(Json args)
        {
            string action = (args["action"].AsString() ?? string.Empty).ToLowerInvariant();

            switch (action)
            {
                case "start":
                case "play":
                    if (!EditorApplication.isPlayingOrWillChangePlaymode) EditorApplication.isPlaying = true;
                    break;
                case "stop":
                case "exit":
                    if (EditorApplication.isPlayingOrWillChangePlaymode) EditorApplication.isPlaying = false;
                    break;
                case "toggle":
                    EditorApplication.isPlaying = !EditorApplication.isPlaying;
                    break;
                case "pause":
                    EditorApplication.isPaused = true;
                    break;
                case "unpause":
                case "resume":
                    EditorApplication.isPaused = false;
                    break;
                case "step":
                    EditorApplication.Step();
                    break;
                default:
                    throw new ArgumentException("Unknown action '" + action +
                                               "'. Use start, stop, toggle, pause, unpause or step.");
            }

            return Json.Object()
                .Set("action", action)
                .Set("isPlaying", EditorApplication.isPlaying)
                .Set("isPaused", EditorApplication.isPaused)
                .Set("isPlayingOrWillChangePlaymode", EditorApplication.isPlayingOrWillChangePlaymode)
                .Set("note", "Entering and leaving Play mode reloads the domain, which drops open connections.");
        }

        [BridgeCommand("editor.menu", Mutating = true, Summary = "Execute an Editor menu item by its path.")]
        [BridgeArg("path", Required = true, Summary = "For example 'Window/General/Console'.")]
        public static Json Menu(Json args)
        {
            string path = args["path"].AsString();
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("'path' is required.");
            bool executed = EditorApplication.ExecuteMenuItem(path);
            if (!executed)
                throw new InvalidOperationException("The Editor refused to execute the menu item '" + path +
                                                    "'. It may not exist, or it may be disabled right now.");
            return Json.Object().Set("executed", true).Set("path", path);
        }

        [BridgeCommand("editor.focus", Mutating = true,
            Summary = "Bring the Editor window to the foreground. An unfocused Editor ticks slowly, " +
                      "which matters when verifying a running game.")]
        public static Json Focus(Json args)
        {
            bool focused = BridgeNative.TryFocusEditorWindow(out string error);
            Json result = Json.Object().Set("focused", focused);
            if (!focused && !string.IsNullOrEmpty(error)) result.Set("error", error);
            return result;
        }

        [BridgeCommand("editor.defines", Summary = "Read the scripting define symbols in effect.")]
        public static Json Defines(Json args)
        {
            return Json.Object()
                .Set("defines", Json.FromStrings(EditorUserBuildSettings.activeScriptCompilationDefines))
                .Set("buildTargetGroup", EditorUserBuildSettings.selectedBuildTargetGroup.ToString());
        }

        // ------------------------------------------------------------------ console

        [BridgeCommand("console.read", MainThread = false,
            Summary = "Read captured console output. Works while the Editor is busy, because the bridge " +
                      "mirrors the console to a file.")]
        [BridgeArg("afterSeq", Type = "integer", Default = "0",
            Summary = "Only entries with a sequence number above this. Use the 'sequence' from a previous read.")]
        [BridgeArg("limit", Type = "integer", Default = "200", Summary = "Keep only the newest N matches.")]
        [BridgeArg("errorsOnly", Type = "boolean", Default = "false",
            Summary = "Shorthand for levels of error, assert and exception.")]
        [BridgeArg("levels", Type = "array",
            Summary = "Filter by level: log, warning, error, assert, exception.")]
        [BridgeArg("contains", Summary = "Only entries whose message contains this text.")]
        public static Json ConsoleRead(Json args)
        {
            var levels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string level in args["levels"].AsStringList()) levels.Add(level.ToLowerInvariant());
            if (args["errorsOnly"].AsBool(false))
            {
                levels.Add("error");
                levels.Add("exception");
                levels.Add("assert");
            }

            return BridgeConsole.Read(
                args["afterSeq"].AsLong(0),
                args["limit"].AsInt(200),
                levels,
                args["contains"].AsString());
        }

        [BridgeCommand("console.clear", MainThread = false, Mutating = true,
            Summary = "Clear the bridge's captured console output. Does not clear the Editor's Console window.")]
        public static Json ConsoleClear(Json args)
        {
            BridgeConsole.Clear();
            return Json.Object().Set("cleared", true).Set("sequence", BridgeConsole.Sequence);
        }

        [BridgeCommand("console.write", Mutating = true,
            Summary = "Write a message to the Editor console. Useful as a marker around a batch of work.")]
        [BridgeArg("message", Required = true)]
        [BridgeArg("level", Default = "log", Summary = "log, warning or error.")]
        public static Json ConsoleWrite(Json args)
        {
            string message = args["message"].AsString(string.Empty);
            switch ((args["level"].AsString("log") ?? "log").ToLowerInvariant())
            {
                case "warning":
                    Debug.LogWarning(message);
                    break;
                case "error":
                    Debug.LogError(message);
                    break;
                default:
                    Debug.Log(message);
                    break;
            }

            return Json.Object().Set("written", true).Set("sequence", BridgeConsole.Sequence);
        }
    }
}
