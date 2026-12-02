using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace NPTP.UnityBridge.Commands
{
    /// <summary>
    /// Arbitrary C#, compiled against the running Editor's own assemblies and invoked on the main thread.
    /// This is the escape hatch: anything the typed commands do not cover is still one call away.
    /// </summary>
    internal static class BridgeScriptCommands
    {
        [BridgeCommand("script.eval", MainThread = false, Mutating = true, TimeoutMilliseconds = 120000,
            Summary = "Compile and run a C# snippet inside the Editor. Statements by default; set " +
                      "'expression' to evaluate a single expression and get its value back. The snippet " +
                      "may 'return' a value, which is serialised into the result.")]
        [BridgeArg("code", Required = true, Summary = "C# statements, or an expression when 'expression' is true.")]
        [BridgeArg("expression", Type = "boolean", Default = "false",
            Summary = "Treat 'code' as a single expression and return its value.")]
        [BridgeArg("usings", Type = "array", Summary = "Extra namespaces, on top of the usual Unity ones.")]
        [BridgeArg("maxDepth", Type = "integer", Default = "3",
            Summary = "How deep to serialise the returned value.")]
        [BridgeArg("compileTimeoutMs", Type = "integer", Default = "60000")]
        [BridgeArg("runTimeoutMs", Type = "integer", Default = "60000",
            Summary = "How long to wait for the Editor main thread to run the snippet.")]
        public static Json Eval(Json args)
        {
            if (!BridgeSettings.AllowScriptEval)
                throw new InvalidOperationException(
                    "script.eval is disabled for this Editor. Turn it back on under Tools > Unity Bridge.");

            string code = args["code"].AsString();
            if (string.IsNullOrEmpty(code)) throw new ArgumentException("'code' is required.");

            return Run(
                compile: defines => BridgeScriptCompiler.CompileSnippet(
                    code,
                    args["expression"].AsBool(false),
                    args["usings"].AsStringList(),
                    defines,
                    args["compileTimeoutMs"].AsInt(60000)),
                maxDepth: args["maxDepth"].AsInt(BridgeValues.DefaultMaxDepth),
                runTimeout: args["runTimeoutMs"].AsInt(60000));
        }

        [BridgeCommand("script.run", MainThread = false, Mutating = true, TimeoutMilliseconds = 180000,
            Summary = "Compile a complete C# source file and invoke a static method in it. Use this for " +
                      "anything long enough that a snippet gets unwieldy.")]
        [BridgeArg("path", Summary = "Path to a .cs file. Either this or 'source' is required.")]
        [BridgeArg("source", Summary = "The C# source itself, as an alternative to 'path'.")]
        [BridgeArg("entry", Required = true, Summary = "The static method to call, as Type.Method.")]
        [BridgeArg("maxDepth", Type = "integer", Default = "3")]
        [BridgeArg("compileTimeoutMs", Type = "integer", Default = "120000")]
        [BridgeArg("runTimeoutMs", Type = "integer", Default = "120000")]
        public static Json RunFile(Json args)
        {
            if (!BridgeSettings.AllowScriptEval)
                throw new InvalidOperationException(
                    "script.run is disabled for this Editor. Turn it back on under Tools > Unity Bridge.");

            string source = args["source"].AsString();
            string path = args["path"].AsString();

            if (string.IsNullOrEmpty(source))
            {
                if (string.IsNullOrEmpty(path)) throw new ArgumentException("Pass either 'path' or 'source'.");
                string full = Path.IsPathRooted(path) ? path : Path.Combine(BridgeEnvironment.ProjectRoot, path);
                if (!File.Exists(full)) throw new FileNotFoundException("No file at '" + full + "'.");
                source = File.ReadAllText(full);
            }

            string entry = args["entry"].AsString();
            if (string.IsNullOrEmpty(entry)) throw new ArgumentException("'entry' is required, as Type.Method.");

            return Run(
                compile: defines => BridgeScriptCompiler.CompileSource(source, entry, defines,
                    args["compileTimeoutMs"].AsInt(120000)),
                maxDepth: args["maxDepth"].AsInt(BridgeValues.DefaultMaxDepth),
                runTimeout: args["runTimeoutMs"].AsInt(120000));
        }

        [BridgeCommand("script.compiler", MainThread = false,
            Summary = "Report which compiler the bridge will use and how many assemblies it references. " +
                      "Diagnostic, for when script.eval will not compile.")]
        [BridgeArg("includeReferences", Type = "boolean", Default = "false",
            Summary = "List every referenced assembly path, not just the count.")]
        public static Json Compiler(Json args)
        {
            bool found = BridgeScriptCompiler.TryFindCompiler(out string executable, out string leading,
                out string error);
            List<string> references = BridgeScriptCompiler.ReferencePaths();

            Json result = Json.Object()
                .Set("found", found)
                .Set("executable", executable)
                .Set("leadingArgument", leading)
                .Set("referenceCount", references.Count)
                .Set("evalDirectory", BridgeEnvironment.EvalDirectory)
                .Set("cachedCompilations", BridgeScriptCompiler.CacheCount);
            if (!found) result.Set("error", error);
            if (args["includeReferences"].AsBool(false)) result.Set("references", Json.FromStrings(references));
            return result;
        }

        private static Json Run(Func<string, BridgeScriptCompiler.Result> compile, int maxDepth, int runTimeout)
        {
            // Defines are main thread state, so fetch them first, then compile off the main thread so a
            // slow compile does not hold the Editor.
            string defines = "UNITY_EDITOR";
            if (BridgeDispatcher.TryRun(
                    () => Json.Object().Set("defines", BridgeScriptCompiler.CurrentDefines()),
                    10000, out Json definesResult, out BridgeFailure _))
                defines = definesResult["defines"].AsString("UNITY_EDITOR");

            BridgeScriptCompiler.Result compiled = compile(defines);

            if (!compiled.Success)
            {
                Json detail = Json.Object()
                    .Set("compiled", false)
                    .Set("errors", Json.FromStrings(compiled.Errors))
                    .Set("warnings", Json.FromStrings(compiled.Warnings));
                if (!string.IsNullOrEmpty(compiled.Diagnostics)) detail.Set("diagnostics", compiled.Diagnostics);
                throw new BridgeCommandException("The snippet did not compile.", detail);
            }

            long consoleBefore = BridgeConsole.Sequence;
            var stopwatch = Stopwatch.StartNew();

            if (!BridgeDispatcher.TryRun(() => Invoke(compiled.Entry, maxDepth), runTimeout,
                    out Json invoked, out BridgeFailure failure))
            {
                Json details = failure.Details ?? Json.Object();
                details.Set("compiled", true).Set("ran", false);
                throw new BridgeCommandException(failure.Message, details, failure.Kind);
            }

            stopwatch.Stop();

            Json logs = BridgeConsole.Read(consoleBefore, 100, null, null);

            return Json.Object()
                .Set("compiled", true)
                .Set("fromCache", compiled.FromCache)
                .Set("compileMs", compiled.CompileMilliseconds)
                .Set("runMs", stopwatch.ElapsedMilliseconds)
                .Set("warnings", Json.FromStrings(compiled.Warnings))
                .Set("returned", invoked["returned"])
                .Set("value", invoked["value"])
                .Set("logs", logs["entries"])
                .Set("consoleSequence", logs["sequence"]);
        }

        private static Json Invoke(MethodInfo method, int maxDepth)
        {
            object[] arguments = method.GetParameters().Length == 0 ? null : new object[method.GetParameters().Length];
            object returned;

            try
            {
                returned = method.Invoke(null, arguments);
            }
            catch (TargetInvocationException invocation) when (invocation.InnerException != null)
            {
                Exception inner = invocation.InnerException;
                throw new BridgeCommandException(
                    "The snippet threw " + inner.GetType().Name + ": " + inner.Message,
                    Json.Object()
                        .Set("compiled", true)
                        .Set("ran", true)
                        .Set("threw", inner.GetType().FullName)
                        .Set("message", inner.Message)
                        .Set("stack", inner.StackTrace));
            }

            bool hasValue = method.ReturnType != typeof(void) && returned != null;
            return Json.Object()
                .Set("returned", hasValue)
                .Set("value", hasValue ? BridgeValues.ToJson(returned, maxDepth) : Json.Null);
        }
    }
}
