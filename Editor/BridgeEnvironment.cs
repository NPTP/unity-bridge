using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// Paths and identity for the bridge. Everything the bridge writes lives under Library, which is
    /// per machine and never version controlled.
    /// </summary>
    internal static class BridgeEnvironment
    {
        public const string Version = "0.1.0";

        /// <summary>First port tried. The server walks upward from here so several Editors can coexist.</summary>
        public const int BasePort = 50721;
        public const int PortScanRange = 32;

        private static string projectRoot;
        private static string unityVersion;
        private static string editorApplicationPath;
        private static string editorContentsPath;
        private static int processId;
        private static string packageRoot;

        public const string PackageName = "com.nptp.unity-bridge";

        /// <summary>
        /// Captures everything that is main thread only, so worker threads can read it freely later.
        /// Must be called from the main thread during load.
        /// </summary>
        public static void Capture()
        {
            projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            unityVersion = Application.unityVersion;
            editorApplicationPath = EditorApplication.applicationPath;
            editorContentsPath = EditorApplication.applicationContentsPath;
            processId = System.Diagnostics.Process.GetCurrentProcess().Id;
            packageRoot = FindPackageRoot();
        }

        /// <summary>
        /// Where Unity put this package: Packages/ when embedded, a hashed folder under
        /// Library/PackageCache when installed from git or a registry, or anywhere for a file: path.
        /// </summary>
        private static string FindPackageRoot()
        {
            try
            {
                var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(BridgeEnvironment).Assembly);
                if (info != null && !string.IsNullOrEmpty(info.resolvedPath)) return Path.GetFullPath(info.resolvedPath);
            }
            catch
            {
                // Fall through: the launcher still searches the usual places itself.
            }

            return null;
        }

        public static string ProjectRoot => projectRoot;
        public static string UnityVersion => unityVersion;
        public static string EditorApplicationPath => editorApplicationPath;
        public static string EditorContentsPath => editorContentsPath;
        public static int ProcessId => processId;
        public static string PackageRoot => packageRoot;

        public static string ProjectName => string.IsNullOrEmpty(projectRoot)
            ? string.Empty
            : new DirectoryInfo(projectRoot).Name;

        public static string StateDirectory => Path.Combine(projectRoot, "Library", "UnityBridge");
        public static string InstanceFilePath => Path.Combine(StateDirectory, "instance.json");
        public static string ConsoleLogPath => Path.Combine(StateDirectory, "console.ndjson");
        public static string ScratchDirectory => Path.Combine(StateDirectory, "scratch");
        public static string EvalDirectory => Path.Combine(StateDirectory, "eval");
        public static string TestsDirectory => Path.Combine(StateDirectory, "tests");
        public static string CaptureDirectory => Path.Combine(StateDirectory, "captures");

        /// <summary>A stable path to the CLI, whichever way the package was installed.</summary>
        public static string LauncherPath => Path.Combine(StateDirectory, "ub.py");

        public static void EnsureDirectories()
        {
            EnsureDirectory(StateDirectory);
            EnsureDirectory(ScratchDirectory);
            EnsureDirectory(EvalDirectory);
            EnsureDirectory(TestsDirectory);
            EnsureDirectory(CaptureDirectory);
        }

        public static void EnsureDirectory(string path)
        {
            try
            {
                if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            }
            catch (Exception exception)
            {
                Debug.LogWarning("[UnityBridge] Could not create directory '" + path + "': " + exception.Message);
            }
        }

        public static void WriteInstanceFile(int port)
        {
            try
            {
                EnsureDirectories();
                Json instance = Json.Object()
                    .Set("bridgeVersion", Version)
                    .Set("protocol", 1)
                    .Set("port", port)
                    .Set("pid", ProcessId)
                    .Set("projectPath", projectRoot)
                    .Set("projectName", ProjectName)
                    .Set("unityVersion", unityVersion)
                    .Set("editorPath", editorApplicationPath)
                    .Set("startedAtUtc", DateTime.UtcNow.ToString("o"));
                AtomicWrite(InstanceFilePath, instance.ToJson(true));
            }
            catch (Exception exception)
            {
                Debug.LogWarning("[UnityBridge] Could not write the instance file: " + exception.Message);
            }
        }

        public static void DeleteInstanceFile()
        {
            try
            {
                if (File.Exists(InstanceFilePath)) File.Delete(InstanceFilePath);
            }
            catch
            {
                // A stale instance file is harmless: the client checks the process is alive.
            }
        }

        /// <summary>
        /// Writes Library/UnityBridge/ub.py, a launcher for the CLI that lives at the same path however
        /// the package was installed. A git or registry install sits in Library/PackageCache under a
        /// folder named for its hash, which changes with every update, so anything that names the CLI
        /// directly (a shell alias, .mcp.json) would break on the next update. The launcher tries the
        /// path recorded here first, then searches the usual places itself, so it also survives an
        /// update that lands before the Editor next loads.
        /// </summary>
        public static void WriteLauncher()
        {
            try
            {
                string recorded = string.IsNullOrEmpty(packageRoot)
                    ? string.Empty
                    : Path.Combine(packageRoot, "Cli~", "ub.py").Replace('\\', '/');

                string contents =
                    "#!/usr/bin/env python3\n" +
                    "# Written by the " + PackageName + " package each time the Editor loads it; edits are overwritten.\n" +
                    "# Runs the bridge's CLI from wherever Unity put the package, so tools can name this file\n" +
                    "# instead of a package cache folder whose name changes with every update.\n" +
                    "import glob, os, runpy, sys\n" +
                    "\n" +
                    "RECORDED = \"" + recorded + "\"\n" +
                    "PACKAGE = \"" + PackageName + "\"\n" +
                    "\n" +
                    "def candidates():\n" +
                    "    yield RECORDED\n" +
                    "    project = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))\n" +
                    "    yield os.path.join(project, \"Packages\", PACKAGE, \"Cli~\", \"ub.py\")\n" +
                    "    cached = glob.glob(os.path.join(project, \"Library\", \"PackageCache\", PACKAGE + \"@*\", \"Cli~\", \"ub.py\"))\n" +
                    "    for path in sorted(cached, key=os.path.getmtime, reverse=True):\n" +
                    "        yield path\n" +
                    "\n" +
                    "for path in candidates():\n" +
                    "    if path and os.path.isfile(path):\n" +
                    "        sys.argv[0] = path\n" +
                    "        runpy.run_path(path, run_name=\"__main__\")\n" +
                    "        break\n" +
                    "else:\n" +
                    "    sys.stderr.write(\"ub: the \" + PACKAGE + \" CLI was not found. Is the package still installed?\\n\")\n" +
                    "    sys.exit(3)\n";

                if (File.Exists(LauncherPath) && File.ReadAllText(LauncherPath) == contents) return;
                AtomicWrite(LauncherPath, contents);
            }
            catch (Exception exception)
            {
                Debug.LogWarning("[UnityBridge] Could not write the CLI launcher: " + exception.Message);
            }
        }

        /// <summary>Writes through a temp file then moves, so a reader never sees a half written file.</summary>
        public static void AtomicWrite(string path, string contents)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) EnsureDirectory(directory);
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, contents);
            if (File.Exists(path)) File.Delete(path);
            File.Move(temporary, path);
        }

        /// <summary>Turns an absolute path inside the project into a project relative one.</summary>
        public static string ToProjectRelativePath(string absolutePath)
        {
            if (string.IsNullOrEmpty(absolutePath)) return absolutePath;
            string full = absolutePath.Replace('\\', '/');
            string root = projectRoot.Replace('\\', '/').TrimEnd('/') + "/";
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full.Substring(root.Length) : full;
        }
    }
}
