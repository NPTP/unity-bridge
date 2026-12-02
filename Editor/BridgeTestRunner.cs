using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// Runs the project's tests and records the result where a client can read it.
    /// <para>
    /// A test run cannot be answered inside one command. An EditMode run spans many frames, and a
    /// PlayMode run reloads the domain twice, which destroys any in memory state and drops the client's
    /// connection. So every event the test framework reports is appended to a file under Library, the run
    /// id is handed back immediately, and the client polls. Callbacks are re-registered on every domain
    /// load, so a run that straddles a reload keeps reporting.
    /// </para>
    /// </summary>
    [InitializeOnLoad]
    internal static class BridgeTestRunner
    {
        private const string ActiveRunKey = "NPTP.UnityBridge.ActiveTestRun";
        private const string ActiveListKey = "NPTP.UnityBridge.ActiveTestList";
        private const string StartSceneRestoreKey = "NPTP.UnityBridge.PlayModeStartSceneRestore";

        private static readonly object gate = new object();
        private static TestRunnerApi api;

        // test.status answers off the main thread on purpose, so it works while a run is going.
        // SessionState is main thread only, so the ids it holds are mirrored here: written on the
        // main thread when a run starts, and re-read from SessionState on every domain load.
        private static volatile string cachedRunId = string.Empty;
        private static volatile string cachedListId = string.Empty;

        static BridgeTestRunner()
        {
            // Registration lives in the domain, so it has to happen again after every reload.
            try
            {
                cachedRunId = SessionState.GetString(ActiveRunKey, string.Empty);
                cachedListId = SessionState.GetString(ActiveListKey, string.Empty);
                api = ScriptableObject.CreateInstance<TestRunnerApi>();
                api.RegisterCallbacks(new Callbacks());

                // An Editor restart, or anything else that ended a run without the callbacks firing,
                // can leave the project's play mode start scene overridden. Put it back.
                if (string.IsNullOrEmpty(cachedRunId)) RestorePlayModeStartScene();
            }
            catch (Exception exception)
            {
                Debug.LogWarning("[UnityBridge] Could not register test callbacks: " + exception.Message);
            }
        }

        /// <summary>
        /// Clears any play mode start scene override for the duration of a PlayMode test run.
        /// <para>
        /// A project is free to set <c>EditorSceneManager.playModeStartScene</c>, usually to force a
        /// bootstrap scene to load first, and plenty do. The PlayMode test runner creates its own scene
        /// and enters Play mode expecting to land in it; an override replaces that scene with the
        /// project's, the runner's driver goes with it, and the run simply never starts. From outside it
        /// looks like a hang, with the game merrily running.
        /// </para>
        /// <para>
        /// Subscribing here rather than at load is deliberate: handlers run in subscription order, and a
        /// project sets this from its own load-time hook, so subscribing when the run starts puts this
        /// last and lets it have the final word.
        /// </para>
        /// </summary>
        private static void SuppressPlayModeStartScene()
        {
            SceneAsset current = EditorSceneManager.playModeStartScene;
            string path = current == null ? string.Empty : AssetDatabase.GetAssetPath(current);
            SessionState.SetString(StartSceneRestoreKey, path);

            EditorSceneManager.playModeStartScene = null;

            EditorApplication.playModeStateChanged -= ForceNoStartScene;
            EditorApplication.playModeStateChanged += ForceNoStartScene;
        }

        private static void ForceNoStartScene(PlayModeStateChange state)
        {
            if (state != PlayModeStateChange.ExitingEditMode) return;
            if (string.IsNullOrEmpty(ActiveRunId)) return;
            EditorSceneManager.playModeStartScene = null;
        }

        private static void RestorePlayModeStartScene()
        {
            EditorApplication.playModeStateChanged -= ForceNoStartScene;

            string path = SessionState.GetString(StartSceneRestoreKey, null);
            if (path == null) return;

            EditorSceneManager.playModeStartScene = string.IsNullOrEmpty(path)
                ? null
                : AssetDatabase.LoadAssetAtPath<SceneAsset>(path);
            SessionState.EraseString(StartSceneRestoreKey);
        }

        private static TestRunnerApi Api
        {
            get
            {
                if (api == null) api = ScriptableObject.CreateInstance<TestRunnerApi>();
                return api;
            }
        }

        public static string ActiveRunId => cachedRunId;

        private static string EventPath(string runId)
        {
            return Path.Combine(BridgeEnvironment.TestsDirectory, runId + ".ndjson");
        }

        private static string SummaryPath(string runId)
        {
            return Path.Combine(BridgeEnvironment.TestsDirectory, runId + ".json");
        }

        // ---------------------------------------------------------------------- run

        public static Json StartRun(string mode, string filterName, List<string> categories,
            List<string> assemblies, List<string> testNames, bool force, bool keepStartScene)
        {
            string existing = ActiveRunId;
            if (!force && !string.IsNullOrEmpty(existing) && !IsFinished(existing))
                throw new BridgeCommandException(
                    "Test run '" + existing + "' is still going. Read test.status, wait for it to finish, " +
                    "or call test.cancel. A run that never starts is usually a PlayMode run in a project " +
                    "whose own startup code loads scenes over the test scene.",
                    Json.Object().Set("runId", existing));

            TestMode testMode = ParseMode(mode);
            string runId = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + testMode;

            BridgeEnvironment.EnsureDirectory(BridgeEnvironment.TestsDirectory);
            File.WriteAllText(EventPath(runId), string.Empty, Encoding.UTF8);

            var filter = new Filter { testMode = testMode };
            if (!string.IsNullOrEmpty(filterName)) filter.testNames = new[] { filterName };
            if (testNames != null && testNames.Count > 0) filter.testNames = testNames.ToArray();
            if (categories != null && categories.Count > 0) filter.categoryNames = categories.ToArray();
            if (assemblies != null && assemblies.Count > 0) filter.assemblyNames = assemblies.ToArray();

            SessionState.SetString(ActiveRunKey, runId);
            cachedRunId = runId;

            string suppressedStartScene = null;
            if (testMode == TestMode.PlayMode && !keepStartScene)
            {
                SceneAsset existingStartScene = EditorSceneManager.playModeStartScene;
                suppressedStartScene = existingStartScene == null
                    ? null
                    : AssetDatabase.GetAssetPath(existingStartScene);
                SuppressPlayModeStartScene();
            }

            WriteSummary(runId, Json.Object()
                .Set("runId", runId)
                .Set("mode", testMode.ToString())
                .Set("status", "starting")
                .Set("startedAtUtc", DateTime.UtcNow.ToString("o")));

            Api.Execute(new ExecutionSettings(filter));

            Json started = Json.Object()
                .Set("runId", runId)
                .Set("mode", testMode.ToString())
                .Set("status", "starting");

            if (suppressedStartScene != null)
                started.Set("suppressedPlayModeStartScene", suppressedStartScene);

            return started
                .Set("note", testMode == TestMode.PlayMode
                    ? "A PlayMode run enters Play mode and reloads the domain, which drops this connection. " +
                      "Reconnect and poll test.status with this runId."
                    : "Poll test.status with this runId.");
        }

        /// <summary>
        /// Abandons a run. The test framework in this Unity version exposes no way to stop a run, so a
        /// PlayMode run is stopped by leaving Play mode, and the record is marked cancelled either way.
        /// Without this a run that never starts would block every later run.
        /// </summary>
        public static Json Cancel(string runId, bool exitPlayMode)
        {
            if (string.IsNullOrEmpty(runId)) runId = ActiveRunId;
            if (string.IsNullOrEmpty(runId))
                return Json.Object().Set("cancelled", false).Set("note", "No test run to cancel.");

            Json summary = ReadSummary(runId) ?? Json.Object().Set("runId", runId);
            bool alreadyFinished = IsFinished(runId);

            if (!alreadyFinished)
            {
                summary.Set("status", "cancelled");
                summary.Set("cancelledAtUtc", DateTime.UtcNow.ToString("o"));
                WriteSummary(runId, summary);
            }

            SessionState.SetString(ActiveRunKey, string.Empty);
            cachedRunId = string.Empty;
            RestorePlayModeStartScene();

            bool leftPlayMode = false;
            if (exitPlayMode && EditorApplication.isPlayingOrWillChangePlaymode)
            {
                EditorApplication.isPlaying = false;
                leftPlayMode = true;
            }

            return Json.Object()
                .Set("cancelled", !alreadyFinished)
                .Set("runId", runId)
                .Set("alreadyFinished", alreadyFinished)
                .Set("leftPlayMode", leftPlayMode);
        }

        public static Json Status(string runId, bool includeEvents, int limit)
        {
            if (string.IsNullOrEmpty(runId)) runId = ActiveRunId;
            if (string.IsNullOrEmpty(runId))
                return Json.Object().Set("runId", Json.Null).Set("status", "none")
                    .Set("note", "No test run has been started in this Editor session.");

            Json summary = ReadSummary(runId) ?? Json.Object().Set("runId", runId).Set("status", "unknown");

            var results = new List<Json>();
            int passed = 0, failed = 0, skipped = 0, inconclusive = 0;

            foreach (Json entry in ReadEvents(runId))
            {
                if (entry["event"].AsString() != "testFinished") continue;
                if (entry["isSuite"].AsBool(false)) continue;

                switch ((entry["result"].AsString(string.Empty) ?? string.Empty).ToLowerInvariant())
                {
                    case "passed":
                        passed++;
                        break;
                    case "failed":
                        failed++;
                        break;
                    case "skipped":
                        skipped++;
                        break;
                    default:
                        inconclusive++;
                        break;
                }

                results.Add(entry);
            }

            Json failures = Json.Array();
            foreach (Json entry in results)
            {
                if ((entry["result"].AsString(string.Empty) ?? string.Empty).ToLowerInvariant() != "failed") continue;
                failures.Add(Json.Object()
                    .Set("name", entry["fullName"])
                    .Set("message", entry["message"])
                    .Set("stack", entry["stack"])
                    .Set("durationSeconds", entry["duration"]));
            }

            summary.Set("counts", Json.Object()
                .Set("total", results.Count)
                .Set("passed", passed)
                .Set("failed", failed)
                .Set("skipped", skipped)
                .Set("inconclusive", inconclusive));
            summary.Set("failures", failures);
            summary.Set("finished", IsFinished(runId));

            if (includeEvents)
            {
                Json events = Json.Array();
                int skip = limit > 0 && results.Count > limit ? results.Count - limit : 0;
                for (int i = skip; i < results.Count; i++) events.Add(results[i]);
                summary.Set("tests", events);
                summary.Set("testsTruncated", skip > 0);
            }

            return summary;
        }

        public static Json ListRuns()
        {
            Json runs = Json.Array();
            if (Directory.Exists(BridgeEnvironment.TestsDirectory))
            {
                foreach (string path in Directory.GetFiles(BridgeEnvironment.TestsDirectory, "*.json"))
                {
                    // Skip the ".tests.json" files, which hold test listings rather than runs.
                    if (path.EndsWith(".tests.json", StringComparison.OrdinalIgnoreCase)) continue;
                    Json summary = ReadSummary(Path.GetFileNameWithoutExtension(path));
                    if (summary != null) runs.Add(summary);
                }
            }

            return Json.Object().Set("runs", runs).Set("activeRunId", ActiveRunId);
        }

        public static bool IsFinished(string runId)
        {
            Json summary = ReadSummary(runId);
            string status = summary == null ? null : summary["status"].AsString();
            return status == "finished" || status == "failedToStart" || status == "cancelled";
        }

        // --------------------------------------------------------------------- list

        public static Json StartListing(string mode)
        {
            TestMode testMode = ParseMode(mode);
            string listId = "list-" + testMode + "-" + DateTime.UtcNow.ToString("HHmmss");
            string path = Path.Combine(BridgeEnvironment.TestsDirectory, listId + ".tests.json");

            BridgeEnvironment.EnsureDirectory(BridgeEnvironment.TestsDirectory);
            if (File.Exists(path)) File.Delete(path);
            SessionState.SetString(ActiveListKey, listId);
            cachedListId = listId;

            Api.RetrieveTestList(testMode, root =>
            {
                Json tests = Json.Array();
                Collect(root, tests);
                try
                {
                    BridgeEnvironment.AtomicWrite(path, Json.Object()
                        .Set("listId", listId)
                        .Set("mode", testMode.ToString())
                        .Set("tests", tests)
                        .Set("count", tests.Count)
                        .ToJson(true));
                }
                catch (Exception exception)
                {
                    Debug.LogWarning("[UnityBridge] Could not write the test list: " + exception.Message);
                }
            });

            return Json.Object()
                .Set("listId", listId)
                .Set("mode", testMode.ToString())
                .Set("note", "The test framework answers asynchronously. Poll test.list_result with this listId.");
        }

        public static Json ListResult(string listId)
        {
            if (string.IsNullOrEmpty(listId)) listId = cachedListId;
            if (string.IsNullOrEmpty(listId))
                throw new ArgumentException("No test listing has been started. Call test.list first.");

            string path = Path.Combine(BridgeEnvironment.TestsDirectory, listId + ".tests.json");
            if (!File.Exists(path))
                return Json.Object().Set("listId", listId).Set("ready", false)
                    .Set("note", "Still retrieving. Poll again.");

            Json parsed = Json.Parse(File.ReadAllText(path));
            parsed.Set("ready", true);
            return parsed;
        }

        private static void Collect(ITestAdaptor node, Json into)
        {
            if (node == null) return;

            if (!node.IsSuite)
            {
                into.Add(Json.Object()
                    .Set("name", node.Name)
                    .Set("fullName", node.FullName)
                    .Set("categories", Json.FromStrings(node.Categories ?? new string[0]))
                    .Set("runState", node.RunState.ToString()));
                return;
            }

            if (node.Children == null) return;
            foreach (ITestAdaptor child in node.Children) Collect(child, into);
        }

        private static TestMode ParseMode(string mode)
        {
            switch ((mode ?? "editmode").Trim().ToLowerInvariant())
            {
                case "playmode":
                case "play":
                    return TestMode.PlayMode;
                case "editmode":
                case "edit":
                case "":
                    return TestMode.EditMode;
                default:
                    throw new ArgumentException("'" + mode + "' is not a test mode. Use EditMode or PlayMode.");
            }
        }

        // ------------------------------------------------------------------ storage

        private static void WriteSummary(string runId, Json summary)
        {
            try
            {
                lock (gate) BridgeEnvironment.AtomicWrite(SummaryPath(runId), summary.ToJson(true));
            }
            catch (Exception exception)
            {
                Debug.LogWarning("[UnityBridge] Could not write the test summary: " + exception.Message);
            }
        }

        private static Json ReadSummary(string runId)
        {
            try
            {
                string path = SummaryPath(runId);
                if (!File.Exists(path)) return null;
                return Json.TryParse(File.ReadAllText(path), out Json parsed, out string _) ? parsed : null;
            }
            catch
            {
                return null;
            }
        }

        private static void AppendEvent(string runId, Json entry)
        {
            try
            {
                lock (gate)
                {
                    File.AppendAllText(EventPath(runId), entry.ToJson(false) + "\n", Encoding.UTF8);
                }
            }
            catch (Exception exception)
            {
                Debug.LogWarning("[UnityBridge] Could not record a test event: " + exception.Message);
            }
        }

        private static IEnumerable<Json> ReadEvents(string runId)
        {
            string path = EventPath(runId);
            if (!File.Exists(path)) yield break;

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    if (Json.TryParse(line, out Json parsed, out string _)) yield return parsed;
                }
            }
        }

        // ---------------------------------------------------------------- callbacks

        private sealed class Callbacks : ICallbacks
        {
            public void RunStarted(ITestAdaptor testsToRun)
            {
                string runId = ActiveRunId;
                if (string.IsNullOrEmpty(runId)) return;

                Json summary = ReadSummary(runId) ?? Json.Object().Set("runId", runId);
                summary.Set("status", "running");
                summary.Set("rootTest", testsToRun?.FullName);
                summary.Set("expectedCount", CountTests(testsToRun));
                WriteSummary(runId, summary);
            }

            public void RunFinished(ITestResultAdaptor result)
            {
                string runId = ActiveRunId;
                if (string.IsNullOrEmpty(runId)) return;

                Json summary = ReadSummary(runId) ?? Json.Object().Set("runId", runId);
                summary.Set("status", "finished");
                summary.Set("finishedAtUtc", DateTime.UtcNow.ToString("o"));
                SessionState.SetString(ActiveRunKey, string.Empty);
                cachedRunId = string.Empty;
                RestorePlayModeStartScene();
                summary.Set("result", result?.TestStatus.ToString());
                summary.Set("durationSeconds", result?.Duration ?? 0);
                summary.Set("passCount", result?.PassCount ?? 0);
                summary.Set("failCount", result?.FailCount ?? 0);
                summary.Set("skipCount", result?.SkipCount ?? 0);
                summary.Set("inconclusiveCount", result?.InconclusiveCount ?? 0);
                WriteSummary(runId, summary);
            }

            public void TestStarted(ITestAdaptor test)
            {
            }

            public void TestFinished(ITestResultAdaptor result)
            {
                string runId = ActiveRunId;
                if (string.IsNullOrEmpty(runId) || result == null) return;

                AppendEvent(runId, Json.Object()
                    .Set("event", "testFinished")
                    .Set("name", result.Test?.Name)
                    .Set("fullName", result.Test?.FullName)
                    .Set("isSuite", result.Test?.IsSuite ?? false)
                    .Set("result", result.TestStatus.ToString())
                    .Set("duration", result.Duration)
                    .Set("message", result.Message)
                    .Set("stack", result.StackTrace)
                    .Set("output", string.IsNullOrEmpty(result.Output) ? null : result.Output));
            }

            private static int CountTests(ITestAdaptor node)
            {
                if (node == null) return 0;
                if (!node.IsSuite) return 1;
                if (node.Children == null) return 0;

                int total = 0;
                foreach (ITestAdaptor child in node.Children) total += CountTests(child);
                return total;
            }
        }
    }
}
