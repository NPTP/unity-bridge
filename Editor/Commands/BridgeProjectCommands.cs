using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;

namespace NPTP.UnityBridge.Commands
{
    /// <summary>Packages, build settings and player builds.</summary>
    internal static class BridgeProjectCommands
    {
        private static Request pendingPackageRequest;
        private static string pendingPackageDescription;

        private static string RequestRecordPath =>
            Path.Combine(BridgeEnvironment.StateDirectory, "package-request.json");

        // ----------------------------------------------------------------- packages

        [BridgeCommand("package.list", TimeoutMilliseconds = 60000,
            Summary = "The packages this project has resolved, with their versions and sources.")]
        [BridgeArg("filter", Summary = "Only packages whose name or display name contains this text.")]
        public static Json PackageList(Json args)
        {
            string filter = args["filter"].AsString();
            Json items = Json.Array();

            foreach (UnityEditor.PackageManager.PackageInfo package in RegisteredPackages())
            {
                if (!string.IsNullOrEmpty(filter) &&
                    package.name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    (package.displayName ?? string.Empty).IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                items.Add(Json.Object()
                    .Set("name", package.name)
                    .Set("displayName", package.displayName)
                    .Set("version", package.version)
                    .Set("source", package.source.ToString())
                    .Set("resolvedPath", package.resolvedPath)
                    .Set("isDirectDependency", package.isDirectDependency));
            }

            return Json.Object().Set("packages", items).Set("count", items.Count);
        }

        [BridgeCommand("package.add", Mutating = true, TimeoutMilliseconds = 60000,
            Summary = "Add or upgrade a package. The Package Manager resolves asynchronously and then " +
                      "reloads the domain, so poll package.status and then editor.status.")]
        [BridgeArg("identifier", Required = true,
            Summary = "A package id, for example com.unity.inputsystem@1.7.0, or a git url, or file:../path.")]
        public static Json PackageAdd(Json args)
        {
            string identifier = args["identifier"].AsString();
            if (string.IsNullOrEmpty(identifier)) throw new ArgumentException("'identifier' is required.");
            RequireNoPendingRequest();

            pendingPackageRequest = Client.Add(identifier);
            pendingPackageDescription = "add " + identifier;
            BeginRecord("add", identifier);

            return Json.Object()
                .Set("requested", pendingPackageDescription)
                .Set("note", "Poll package.status. A successful resolve recompiles and reloads the domain; " +
                             "package.status reports the outcome either way.");
        }

        [BridgeCommand("package.remove", Mutating = true, TimeoutMilliseconds = 60000,
            Summary = "Remove a package. Resolves asynchronously, like package.add.")]
        [BridgeArg("name", Required = true, Summary = "The package name, for example com.unity.timeline.")]
        public static Json PackageRemove(Json args)
        {
            string name = args["name"].AsString();
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("'name' is required.");
            RequireNoPendingRequest();

            pendingPackageRequest = Client.Remove(name);
            pendingPackageDescription = "remove " + name;
            BeginRecord("remove", name);

            return Json.Object()
                .Set("requested", pendingPackageDescription)
                .Set("note", "Poll package.status.");
        }

        [BridgeCommand("package.status",
            Summary = "How the last package.add or package.remove went. The outcome is recorded to a file, " +
                      "so it survives the domain reload that a successful resolve triggers.")]
        public static Json PackageStatus(Json args)
        {
            if (pendingPackageRequest != null)
            {
                Json live = Json.Object()
                    .Set("pending", !pendingPackageRequest.IsCompleted)
                    .Set("request", pendingPackageDescription)
                    .Set("status", pendingPackageRequest.Status.ToString());

                if (pendingPackageRequest.Status == StatusCode.Failure && pendingPackageRequest.Error != null)
                {
                    live.Set("error", Json.Object()
                        .Set("code", pendingPackageRequest.Error.errorCode.ToString())
                        .Set("message", pendingPackageRequest.Error.message));
                    FinishRecord("failed", pendingPackageRequest.Error.errorCode.ToString(),
                        pendingPackageRequest.Error.message);
                }
                else if (pendingPackageRequest.Status == StatusCode.Success)
                {
                    FinishRecord("succeeded", null, null);
                }

                if (pendingPackageRequest.IsCompleted) pendingPackageRequest = null;
                return live;
            }

            Json record = ReadRecord();
            if (record == null)
                return Json.Object()
                    .Set("pending", false)
                    .Set("note", "No package request has been made through the bridge this session.");

            // No live request, but the record says one is in flight: the domain reloaded under it, which
            // is what a successful resolve does. Settle it against the project as it stands now.
            if (record["status"].AsString() == "inProgress") record = SettleRecordFromProject(record);

            return record.Set("pending", record["status"].AsString() == "inProgress");
        }

        private static void RequireNoPendingRequest()
        {
            if (pendingPackageRequest != null && !pendingPackageRequest.IsCompleted)
                throw new BridgeCommandException(
                    "A package request is already in flight: " + pendingPackageDescription +
                    ". Wait for package.status to complete.",
                    Json.Object().Set("request", pendingPackageDescription));
        }

        private static Json ReadRecord()
        {
            try
            {
                if (!File.Exists(RequestRecordPath)) return null;
                return Json.TryParse(File.ReadAllText(RequestRecordPath), out Json parsed, out string _)
                    ? parsed
                    : null;
            }
            catch (IOException)
            {
                return null;
            }
        }

        private static void BeginRecord(string action, string subject)
        {
            BridgeEnvironment.AtomicWrite(RequestRecordPath, Json.Object()
                .Set("request", action + " " + subject)
                .Set("action", action)
                .Set("subject", subject)
                .Set("status", "inProgress")
                .Set("startedAtUtc", DateTime.UtcNow.ToString("o"))
                .ToJson(true));

            AssemblyReloadEvents.beforeAssemblyReload -= SettleRecordBeforeReload;
            AssemblyReloadEvents.beforeAssemblyReload += SettleRecordBeforeReload;
        }

        private static void FinishRecord(string status, string errorCode, string errorMessage)
        {
            Json record = ReadRecord();
            if (record == null || record["status"].AsString() != "inProgress") return;

            record.Set("status", status).Set("finishedAtUtc", DateTime.UtcNow.ToString("o"));
            if (!string.IsNullOrEmpty(errorCode) || !string.IsNullOrEmpty(errorMessage))
                record.Set("error", Json.Object().Set("code", errorCode).Set("message", errorMessage));

            BridgeEnvironment.AtomicWrite(RequestRecordPath, record.ToJson(true));
        }

        private static void SettleRecordBeforeReload()
        {
            if (pendingPackageRequest == null || !pendingPackageRequest.IsCompleted) return;

            if (pendingPackageRequest.Status == StatusCode.Failure && pendingPackageRequest.Error != null)
                FinishRecord("failed", pendingPackageRequest.Error.errorCode.ToString(),
                    pendingPackageRequest.Error.message);
            else if (pendingPackageRequest.Status == StatusCode.Success)
                FinishRecord("succeeded", null, null);
        }

        /// <summary>
        /// A resolve can reload the domain before anything observes the Request completing, which used to
        /// leave package.status with nothing to say. The registered package list is readable synchronously,
        /// so the outcome can be read off the project instead of off the lost Request.
        /// </summary>
        private static Json SettleRecordFromProject(Json record)
        {
            string action = record["action"].AsString();
            string subject = record["subject"].AsString();
            string name = PackageNameFromSubject(subject);

            if (string.IsNullOrEmpty(name))
            {
                record.Set("status", "unknown")
                    .Set("note", "The domain reloaded while the resolve was in flight, and '" + subject +
                                 "' does not name a package on its own. Read package.list for the outcome.");
            }
            else
            {
                bool installed = IsRegistered(name, out string version);
                bool succeeded = action == "add" ? installed : !installed;

                record.Set("status", succeeded ? "succeeded" : "failed")
                    .Set("resolvedAfterReload", true)
                    .Set("installed", installed)
                    .Set("note", succeeded
                        ? "Settled from the registered package list after a domain reload."
                        : "The domain reloaded and '" + name + "' is " + (installed ? "still" : "not") +
                          " installed, so the resolve did not take. Read console.read for the reason.");

                if (installed) record.Set("version", version);
            }

            record.Set("finishedAtUtc", DateTime.UtcNow.ToString("o"));
            BridgeEnvironment.AtomicWrite(RequestRecordPath, record.ToJson(true));
            return record;
        }

        /// <summary>A package name, for the identifier forms that carry one. Null for a url or a local path.</summary>
        private static string PackageNameFromSubject(string subject)
        {
            if (string.IsNullOrEmpty(subject)) return null;
            if (subject.IndexOf("://", StringComparison.Ordinal) >= 0) return null;
            if (subject.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;
            if (subject.StartsWith("git", StringComparison.OrdinalIgnoreCase) &&
                subject.IndexOf('@') > 0 && subject.IndexOf(':') > 0) return null;

            int at = subject.IndexOf('@');
            return at > 0 ? subject.Substring(0, at) : subject;
        }

        /// <summary>
        /// Every package the project has resolved. 2021.1 made this a public, synchronous call. Before
        /// that the same list sits behind an internal method, and the only public route is an async
        /// Client.List, which is waited on here: it is answered by the package manager process, not by
        /// the Editor's update loop, so blocking the main thread on it does not deadlock.
        /// </summary>
        private static IEnumerable<UnityEditor.PackageManager.PackageInfo> RegisteredPackages()
        {
#if UNITY_2021_1_OR_NEWER
            return UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages();
#else
            MethodInfo getAll = typeof(UnityEditor.PackageManager.PackageInfo).GetMethod("GetAll",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (getAll != null)
            {
                try
                {
                    if (getAll.Invoke(null, null) is UnityEditor.PackageManager.PackageInfo[] all) return all;
                }
                catch (TargetInvocationException)
                {
                    // Fall through to the public route.
                }
            }

            ListRequest request = Client.List(true, true);
            Stopwatch stopwatch = Stopwatch.StartNew();
            while (!request.IsCompleted)
            {
                if (stopwatch.ElapsedMilliseconds > 30000)
                    throw new TimeoutException("The package manager did not list packages within 30s.");
                Thread.Sleep(10);
            }

            if (request.Status != StatusCode.Success)
                throw new InvalidOperationException("The package manager could not list packages: " +
                                                    (request.Error == null ? "unknown error" : request.Error.message));
            return request.Result;
#endif
        }

        private static bool IsRegistered(string name, out string version)
        {
            foreach (UnityEditor.PackageManager.PackageInfo package in RegisteredPackages())
            {
                if (!string.Equals(package.name, name, StringComparison.OrdinalIgnoreCase)) continue;
                version = package.version;
                return true;
            }

            version = null;
            return false;
        }

        // -------------------------------------------------------------------- build

        [BridgeCommand("build.targets", Summary = "The build targets this Editor can build for.")]
        [BridgeArg("supportedOnly", Type = "boolean", Default = "true",
            Summary = "Hide targets whose platform module is not installed.")]
        public static Json BuildTargets(Json args)
        {
            bool supportedOnly = args["supportedOnly"].AsBool(true);
            Json items = Json.Array();

            foreach (BuildTarget target in Enum.GetValues(typeof(BuildTarget)).Cast<BuildTarget>())
            {
                if (target <= 0) continue;
                if (typeof(BuildTarget).GetMember(target.ToString())
                    .Any(member => member.GetCustomAttributes(typeof(ObsoleteAttribute), false).Length > 0))
                    continue;

                BuildTargetGroup group = BuildPipeline.GetBuildTargetGroup(target);
                bool supported = BuildPipeline.IsBuildTargetSupported(group, target);
                if (supportedOnly && !supported) continue;

                items.Add(Json.Object()
                    .Set("target", target.ToString())
                    .Set("group", group.ToString())
                    .Set("supported", supported)
                    .Set("isActive", target == EditorUserBuildSettings.activeBuildTarget));
            }

            return Json.Object()
                .Set("targets", items)
                .Set("active", EditorUserBuildSettings.activeBuildTarget.ToString());
        }

        [BridgeCommand("build.player", Mutating = true, TimeoutMilliseconds = 3600000,
            Summary = "Build a player. This blocks the Editor for as long as the build takes, which can be " +
                      "many minutes, so give the call a long timeout.")]
        [BridgeArg("path", Required = true, Summary = "Output path, for example Builds/Win/Game.exe.")]
        [BridgeArg("target", Summary = "Build target. Defaults to the active one.")]
        [BridgeArg("scenes", Type = "array", Summary = "Scene paths to include. Defaults to Build Settings.")]
        [BridgeArg("development", Type = "boolean", Default = "false",
            Summary = "A development build, with the profiler and script debugging enabled.")]
        [BridgeArg("run", Type = "boolean", Default = "false", Summary = "Run the player once it is built.")]
        public static Json BuildPlayer(Json args)
        {
            string path = args["path"].AsString();
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("'path' is required.");
            if (!Path.IsPathRooted(path)) path = Path.Combine(BridgeEnvironment.ProjectRoot, path);

            BuildTarget target = EditorUserBuildSettings.activeBuildTarget;
            string requestedTarget = args["target"].AsString();
            if (!string.IsNullOrEmpty(requestedTarget) && !Enum.TryParse(requestedTarget, true, out target))
                throw new ArgumentException("'" + requestedTarget +
                                           "' is not a build target. See build.targets for the list.");

            List<string> scenes = args["scenes"].AsStringList();
            if (scenes.Count == 0)
            {
                foreach (EditorBuildSettingsScene scene in EditorBuildSettings.scenes)
                {
                    if (scene.enabled) scenes.Add(scene.path);
                }
            }

            if (scenes.Count == 0)
                throw new InvalidOperationException(
                    "No scenes to build: Build Settings is empty and none were given.");

            BuildOptions options = BuildOptions.None;
            if (args["development"].AsBool(false))
                options |= BuildOptions.Development | BuildOptions.AllowDebugging;
            if (args["run"].AsBool(false)) options |= BuildOptions.AutoRunPlayer;

            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = scenes.ToArray(),
                locationPathName = path,
                target = target,
                options = options
            });

            Json result = Json.Object()
                .Set("result", report.summary.result.ToString())
                .Set("target", target.ToString())
                .Set("outputPath", report.summary.outputPath)
                .Set("totalSeconds", Math.Round(report.summary.totalTime.TotalSeconds, 1))
                .Set("totalSizeBytes", (long)report.summary.totalSize)
                .Set("errors", report.summary.totalErrors)
                .Set("warnings", report.summary.totalWarnings)
                .Set("scenes", Json.FromStrings(scenes));

            if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded)
                throw new BridgeCommandException(
                    "The build did not succeed: " + report.summary.result + " with " +
                    report.summary.totalErrors + " error(s). Read console.read for the details.",
                    result);

            return result;
        }

        [BridgeCommand("build.scenes", Mutating = true,
            Summary = "Read or replace the scene list in Build Settings.")]
        [BridgeArg("set", Type = "array",
            Summary = "Replace the list with these scene paths, all enabled. Omit to only read it.")]
        public static Json BuildScenes(Json args)
        {
            if (args.Has("set"))
            {
                List<string> paths = args["set"].AsStringList();
                var scenes = new List<EditorBuildSettingsScene>();
                var missing = new List<string>();

                foreach (string path in paths)
                {
                    if (AssetDatabase.LoadAssetAtPath<SceneAsset>(path) == null) missing.Add(path);
                    else scenes.Add(new EditorBuildSettingsScene(path, true));
                }

                if (missing.Count > 0)
                    throw new ArgumentException("These are not scene assets: " + string.Join(", ", missing));

                EditorBuildSettings.scenes = scenes.ToArray();
            }

            Json items = Json.Array();
            for (int i = 0; i < EditorBuildSettings.scenes.Length; i++)
            {
                EditorBuildSettingsScene scene = EditorBuildSettings.scenes[i];
                items.Add(Json.Object().Set("index", i).Set("path", scene.path).Set("enabled", scene.enabled));
            }

            return Json.Object().Set("scenes", items).Set("count", items.Count);
        }

        // ------------------------------------------------------------------ project

        [BridgeCommand("project.info", Summary = "Project identity and the settings most worth knowing: " +
                                                 "company, product, version, render pipeline, scripting backend.")]
        public static Json ProjectInfo(Json args)
        {
            var pipeline = UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline;

#if UNITY_2021_2_OR_NEWER
            NamedBuildTarget selectedBuildTarget = NamedBuildTarget.FromBuildTargetGroup(EditorUserBuildSettings.selectedBuildTargetGroup);
#else
            BuildTargetGroup selectedBuildTarget = EditorUserBuildSettings.selectedBuildTargetGroup;
#endif

            return Json.Object()
                .Set("projectName", BridgeEnvironment.ProjectName)
                .Set("projectPath", BridgeEnvironment.ProjectRoot)
                .Set("unityVersion", BridgeEnvironment.UnityVersion)
                .Set("companyName", Application.companyName)
                .Set("productName", Application.productName)
                .Set("bundleVersion", Application.version)
                .Set("renderPipeline", pipeline == null ? "Built-in" : pipeline.GetType().Name)
                .Set("renderPipelineAsset", pipeline == null ? null : AssetDatabase.GetAssetPath(pipeline))
                .Set("colorSpace", PlayerSettings.colorSpace.ToString())
                .Set("activeBuildTarget", EditorUserBuildSettings.activeBuildTarget.ToString())
                .Set("scriptingBackend", PlayerSettings.GetScriptingBackend(selectedBuildTarget).ToString())
                .Set("apiCompatibilityLevel", PlayerSettings.GetApiCompatibilityLevel(selectedBuildTarget).ToString())
                .Set("defines", Json.FromStrings(EditorUserBuildSettings.activeScriptCompilationDefines));
        }

        [BridgeCommand("project.layers", Summary = "The project's layers, tags and sorting layers.")]
        public static Json ProjectLayers(Json args)
        {
            Json layers = Json.Array();
            for (int i = 0; i < 32; i++)
            {
                string name = LayerMask.LayerToName(i);
                if (!string.IsNullOrEmpty(name)) layers.Add(Json.Object().Set("index", i).Set("name", name));
            }

            Json sorting = Json.Array();
            foreach (SortingLayer layer in SortingLayer.layers)
                sorting.Add(Json.Object().Set("id", layer.id).Set("name", layer.name).Set("value", layer.value));

            return Json.Object()
                .Set("layers", layers)
                .Set("tags", Json.FromStrings(UnityEditorInternal.InternalEditorUtility.tags))
                .Set("sortingLayers", sorting);
        }
    }
}
