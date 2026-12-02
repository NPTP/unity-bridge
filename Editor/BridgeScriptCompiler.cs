using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// Compiles and runs C# supplied by a client, which is what gives the bridge the same reach as a
    /// hand written Editor script.
    /// <para>
    /// Unity ships the Roslyn compiler it uses for the project's own scripts: 2021 under
    /// <c>Data/DotNetSdkRoslyn</c>, run by the .NET Core runtime in <c>Data/NetCoreRuntime</c>, and 2020
    /// as a self-contained <c>Data/Tools/Roslyn/csc.exe</c>. The bridge
    /// drives that same compiler directly: no extra dependency, and the snippet compiles against exactly
    /// the assemblies the running Editor has loaded, project code included.
    /// </para>
    /// <para>
    /// Compiling happens off the main thread; only loading the result and invoking it has to be on the
    /// main thread, so a two second compile does not freeze the Editor.
    /// </para>
    /// </summary>
    internal static class BridgeScriptCompiler
    {
        private sealed class Compiled
        {
            public string AssemblyPath;
            public MethodInfo Entry;
        }

        private static readonly Dictionary<string, Compiled> cache = new Dictionary<string, Compiled>(StringComparer.Ordinal);

        private static readonly string[] defaultUsings =
        {
            "System",
            "System.Collections",
            "System.Collections.Generic",
            "System.Linq",
            "System.Text",
            "System.IO",
            "UnityEngine",
            "UnityEngine.SceneManagement",
            "UnityEditor",
            "UnityEditor.SceneManagement",
            "NPTP.UnityBridge"
        };

        public sealed class Result
        {
            public bool Success;
            public string Diagnostics;
            public List<string> Errors = new List<string>();
            public List<string> Warnings = new List<string>();
            public MethodInfo Entry;
            public string AssemblyPath;
            public long CompileMilliseconds;
            public bool FromCache;
        }

        /// <summary>Wraps a snippet in a class and compiles it. Thread safe, and not main thread bound.</summary>
        public static Result CompileSnippet(string code, bool expression, IEnumerable<string> extraUsings,
            string defines, int timeoutMilliseconds)
        {
            var usings = new List<string>(defaultUsings);
            if (extraUsings != null)
            {
                foreach (string entry in extraUsings)
                {
                    if (!string.IsNullOrEmpty(entry) && !usings.Contains(entry)) usings.Add(entry);
                }
            }

            string body = expression
                ? "return (object)(" + code + ");"
                : code;

            string key = Hash(body + "|" + expression + "|" + string.Join(",", usings) + "|" + defines);
            string typeName = "BridgeEval_" + key;

            var source = new StringBuilder();
            foreach (string entry in usings) source.Append("using ").Append(entry).Append(";\n");
            source.Append("using Object = UnityEngine.Object;\n");
            source.Append("public static class ").Append(typeName).Append("\n{\n");
            source.Append("    public static object Run()\n    {\n");
            source.Append("#line 1 \"snippet\"\n");
            source.Append(body).Append('\n');
            source.Append("#line default\n");
            source.Append("        return null;\n");
            source.Append("    }\n}\n");

            return Compile(source.ToString(), typeName + ".Run", key, defines, timeoutMilliseconds);
        }

        /// <summary>Compiles a complete source file and resolves <paramref name="entry"/> as Type.Method.</summary>
        public static Result CompileSource(string source, string entry, string defines, int timeoutMilliseconds)
        {
            string key = Hash(source + "|" + entry + "|" + defines);
            return Compile(source, entry, key, defines, timeoutMilliseconds);
        }

        private static Result Compile(string source, string entryName, string key, string defines,
            int timeoutMilliseconds)
        {
            var result = new Result();

            lock (cache)
            {
                if (cache.TryGetValue(key, out Compiled hit) && hit.Entry != null)
                {
                    result.Success = true;
                    result.Entry = hit.Entry;
                    result.AssemblyPath = hit.AssemblyPath;
                    result.FromCache = true;
                    return result;
                }
            }

            var stopwatch = Stopwatch.StartNew();

            BridgeEnvironment.EnsureDirectory(BridgeEnvironment.EvalDirectory);
            string sourcePath = Path.Combine(BridgeEnvironment.EvalDirectory, "Eval_" + key + ".cs");
            string assemblyPath = Path.Combine(BridgeEnvironment.EvalDirectory, "Eval_" + key + ".dll");
            string responsePath = Path.Combine(BridgeEnvironment.EvalDirectory, "Eval_" + key + ".rsp");

            File.WriteAllText(sourcePath, source, new UTF8Encoding(false));

            if (!File.Exists(assemblyPath))
            {
                if (!TryFindCompiler(out string executable, out string leadingArgument, out string compilerError))
                {
                    result.Errors.Add(compilerError);
                    result.Diagnostics = compilerError;
                    return result;
                }

                var response = new StringBuilder();
                response.Append("-target:library\n");
                response.Append("-nostdlib+\n");
                response.Append("-noconfig\n");
                response.Append("-langversion:").Append(LanguageVersion).Append('\n');
                response.Append("-debug:portable\n");
                response.Append("-optimize-\n");
                // 0162 and 0219 fire constantly on snippets, where a trailing 'return' makes the
                // generated fallback return unreachable and a one-off variable often goes unread.
                response.Append("-nowarn:0162,0169,0219,0414,0649,1701,1702\n");
                response.Append("-out:\"").Append(assemblyPath).Append("\"\n");

                foreach (string define in SplitDefines(defines))
                    response.Append("-define:").Append(define).Append('\n');

                foreach (string reference in ReferencePaths())
                    response.Append("-r:\"").Append(reference).Append("\"\n");

                response.Append('"').Append(sourcePath).Append("\"\n");

                File.WriteAllText(responsePath, response.ToString(), new UTF8Encoding(false));

                string arguments = (string.IsNullOrEmpty(leadingArgument) ? string.Empty : Quote(leadingArgument) + " ") +
                                   "@" + Quote(responsePath);

                if (!RunProcess(executable, arguments, timeoutMilliseconds, out string output, out int exitCode,
                        out string processError))
                {
                    result.Errors.Add(processError);
                    result.Diagnostics = processError;
                    return result;
                }

                result.Diagnostics = output;
                ParseDiagnostics(output, result.Errors, result.Warnings);

                if (exitCode != 0 || !File.Exists(assemblyPath))
                {
                    if (result.Errors.Count == 0)
                        result.Errors.Add("The compiler exited with code " + exitCode +
                                          " and produced no assembly." +
                                          (string.IsNullOrEmpty(output) ? string.Empty : "\n" + output));
                    return result;
                }
            }

            stopwatch.Stop();
            result.CompileMilliseconds = stopwatch.ElapsedMilliseconds;
            result.AssemblyPath = assemblyPath;

            try
            {
                // LoadFrom, not LoadFile, so a repeated eval reuses the already loaded assembly.
                Assembly assembly = Assembly.LoadFrom(assemblyPath);
                int split = entryName.LastIndexOf('.');
                if (split <= 0)
                {
                    result.Errors.Add("Entry point '" + entryName + "' must look like Type.Method.");
                    return result;
                }

                string typeName = entryName.Substring(0, split);
                string methodName = entryName.Substring(split + 1);
                Type type = assembly.GetType(typeName, false, false) ??
                            assembly.GetTypes().FirstOrDefault(candidate => candidate.Name == typeName ||
                                                                           candidate.FullName == typeName);
                if (type == null)
                {
                    result.Errors.Add("The compiled assembly has no type '" + typeName + "'. It contains: " +
                                      string.Join(", ", assembly.GetTypes().Select(t => t.FullName)));
                    return result;
                }

                MethodInfo method = type.GetMethod(methodName,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (method == null)
                {
                    result.Errors.Add("Type '" + typeName + "' has no static method '" + methodName + "'.");
                    return result;
                }

                result.Entry = method;
                result.Success = true;

                lock (cache)
                {
                    cache[key] = new Compiled { AssemblyPath = assemblyPath, Entry = method };
                }
            }
            catch (Exception exception)
            {
                result.Errors.Add("Could not load the compiled assembly: " + exception.Message);
            }

            return result;
        }

        /// <summary>Forgets cached compilations. Called after a domain reload, since the methods are stale.</summary>
        public static void ClearCache()
        {
            lock (cache) cache.Clear();
        }

        public static int CacheCount
        {
            get
            {
                lock (cache) return cache.Count;
            }
        }

        // ------------------------------------------------------------------ compiler

        public static bool TryFindCompiler(out string executable, out string leadingArgument, out string error)
        {
            executable = null;
            leadingArgument = null;
            error = null;

            string contents = BridgeEnvironment.EditorContentsPath;
            if (string.IsNullOrEmpty(contents))
            {
                error = "The Editor contents path is unknown, so the bundled C# compiler cannot be located.";
                return false;
            }

            // Unity 2021: a .NET Core Roslyn, run through the bundled dotnet host.
            string cscDll = Path.Combine(contents, "DotNetSdkRoslyn", "csc.dll");
            string dotnet = Path.Combine(contents, "NetCoreRuntime", IsWindows ? "dotnet.exe" : "dotnet");
            if (File.Exists(cscDll) && File.Exists(dotnet))
            {
                executable = dotnet;
                leadingArgument = cscDll;
                return true;
            }

            // Unity 2020's self-contained Roslyn, plus other layouts, so the package is not pinned to
            // one Editor version.
            string cscExe = Path.Combine(contents, "Tools", "Roslyn", "csc.exe");
            if (File.Exists(cscExe))
            {
                executable = cscExe;
                return true;
            }

            string cscRoslyn = Path.Combine(contents, "Tools", "Roslyn", "csc");
            if (File.Exists(cscRoslyn))
            {
                executable = cscRoslyn;
                return true;
            }

            string mcs = Path.Combine(contents, "MonoBleedingEdge", "bin", IsWindows ? "mcs.bat" : "mcs");
            if (File.Exists(mcs))
            {
                executable = mcs;
                return true;
            }

            error = "No bundled C# compiler found under '" + contents +
                    "'. Looked for DotNetSdkRoslyn/csc.dll, Tools/Roslyn/csc.exe and MonoBleedingEdge/bin/mcs.";
            return false;
        }

        /// <summary>
        /// The C# version Unity compiles the project with. 2020's bundled Roslyn stops at 8.0 and
        /// rejects 9.0 outright, so asking for more than Unity itself uses fails every snippet.
        /// </summary>
#if UNITY_2021_2_OR_NEWER
        private const string LanguageVersion = "9.0";
#else
        private const string LanguageVersion = "8.0";
#endif

        private static bool IsWindows =>
            Environment.OSVersion.Platform == PlatformID.Win32NT;

        /// <summary>
        /// Every loaded assembly that lives on disk, deduplicated by simple name. The running Editor's own
        /// set of assemblies is exactly the right reference set: it includes the project's assemblies and
        /// its packages, at the versions actually loaded.
        /// </summary>
        public static List<string> ReferencePaths()
        {
            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                string name;
                string location;
                try
                {
                    if (assembly.IsDynamic) continue;
                    name = assembly.GetName().Name;
                    location = assembly.Location;
                }
                catch
                {
                    continue;
                }

                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(location)) continue;
                if (name.StartsWith("BridgeEval_", StringComparison.Ordinal)) continue;
                if (name.StartsWith("Eval_", StringComparison.Ordinal)) continue;
                if (!File.Exists(location)) continue;
                if (byName.ContainsKey(name)) continue;
                byName[name] = location;
            }

            return byName.Values.ToList();
        }

        private static IEnumerable<string> SplitDefines(string defines)
        {
            if (string.IsNullOrEmpty(defines)) yield break;
            foreach (string define in defines.Split(';', ',', ' '))
            {
                string trimmed = define.Trim();
                if (trimmed.Length > 0) yield return trimmed;
            }
        }

        /// <summary>Main thread only.</summary>
        public static string CurrentDefines()
        {
            try
            {
                return string.Join(";", EditorUserBuildSettings.activeScriptCompilationDefines);
            }
            catch
            {
                return "UNITY_EDITOR";
            }
        }

        private static bool RunProcess(string executable, string arguments, int timeoutMilliseconds,
            out string output, out int exitCode, out string error)
        {
            output = string.Empty;
            exitCode = -1;
            error = null;

            var standardOutput = new StringBuilder();
            var standardError = new StringBuilder();

            try
            {
                var startInfo = new ProcessStartInfo(executable, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = BridgeEnvironment.ProjectRoot,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                // The compiler host otherwise inherits MSBuild and dotnet variables from the Editor's
                // environment, which can point it at an unrelated SDK.
                startInfo.EnvironmentVariables["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
                startInfo.EnvironmentVariables["DOTNET_NOLOGO"] = "1";
                startInfo.EnvironmentVariables.Remove("MSBuildSDKsPath");

                using (var process = new Process { StartInfo = startInfo })
                {
                    process.OutputDataReceived += (sender, args) =>
                    {
                        if (args.Data != null) standardOutput.AppendLine(args.Data);
                    };
                    process.ErrorDataReceived += (sender, args) =>
                    {
                        if (args.Data != null) standardError.AppendLine(args.Data);
                    };

                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    if (!process.WaitForExit(timeoutMilliseconds))
                    {
                        try
                        {
                            process.Kill();
                        }
                        catch
                        {
                            // Already gone.
                        }

                        error = "The C# compiler did not finish within " + timeoutMilliseconds + "ms.";
                        return false;
                    }

                    exitCode = process.ExitCode;
                }
            }
            catch (Exception exception)
            {
                error = "Could not run the C# compiler '" + executable + "': " + exception.Message;
                return false;
            }

            output = (standardOutput.ToString() + standardError.ToString()).Trim();
            return true;
        }

        private static void ParseDiagnostics(string output, List<string> errors, List<string> warnings)
        {
            if (string.IsNullOrEmpty(output)) return;

            foreach (string raw in output.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.Contains(": error ")) errors.Add(line);
                else if (line.Contains(": warning ")) warnings.Add(line);
            }
        }

        private static string Quote(string value)
        {
            return value.IndexOf(' ') >= 0 ? "\"" + value + "\"" : value;
        }

        private static string Hash(string value)
        {
            using (var sha = SHA1.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value));
                var builder = new StringBuilder(bytes.Length * 2);
                foreach (byte entry in bytes) builder.Append(entry.ToString("x2"));
                return builder.ToString().Substring(0, 16);
            }
        }
    }
}
