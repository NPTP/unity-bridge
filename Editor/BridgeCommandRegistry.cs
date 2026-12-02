using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace NPTP.UnityBridge
{
    /// <summary>Discovers and runs the commands exposed to bridge clients.</summary>
    internal static class BridgeCommandRegistry
    {
        internal sealed class Entry
        {
            public string Name;
            public string Summary;
            public bool MainThread;
            public bool Mutating;
            public int TimeoutMilliseconds;
            public MethodInfo Method;
            public BridgeArgAttribute[] Args;

            public Json Invoke(Json args)
            {
                object result = Method.Invoke(null, new object[] { args ?? Json.Object() });
                return result as Json ?? Json.Null;
            }

            public Json Describe()
            {
                Json arguments = Json.Array();
                foreach (BridgeArgAttribute arg in Args)
                {
                    Json entry = Json.Object()
                        .Set("name", arg.Name)
                        .Set("type", arg.Type ?? "string")
                        .Set("required", arg.Required);
                    if (!string.IsNullOrEmpty(arg.Summary)) entry.Set("summary", arg.Summary);
                    if (!string.IsNullOrEmpty(arg.Default)) entry.Set("default", arg.Default);
                    arguments.Add(entry);
                }

                return Json.Object()
                    .Set("name", Name)
                    .Set("summary", Summary ?? string.Empty)
                    .Set("group", Name.Contains(".") ? Name.Substring(0, Name.IndexOf('.')) : string.Empty)
                    .Set("mutating", Mutating)
                    .Set("timeoutMs", TimeoutMilliseconds)
                    .Set("args", arguments);
            }
        }

        private static readonly object gate = new object();
        private static Dictionary<string, Entry> commands;

        public static void Invalidate()
        {
            lock (gate) commands = null;
        }

        private static Dictionary<string, Entry> Commands
        {
            get
            {
                // Built lazily, and two connection threads can arrive here at once.
                lock (gate)
                {
                    if (commands == null) Build();
                    return commands;
                }
            }
        }

        private static void Build()
        {
            var built = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

            foreach (MethodInfo method in TypeCache.GetMethodsWithAttribute<BridgeCommandAttribute>())
            {
                var attribute = method.GetCustomAttribute<BridgeCommandAttribute>();
                if (attribute == null) continue;

                if (!method.IsStatic)
                {
                    Debug.LogWarning("[UnityBridge] Command '" + attribute.Name + "' is ignored: " +
                                     Describe(method) + " must be static.");
                    continue;
                }

                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length != 1 || parameters[0].ParameterType != typeof(Json) ||
                    method.ReturnType != typeof(Json))
                {
                    Debug.LogWarning("[UnityBridge] Command '" + attribute.Name + "' is ignored: " +
                                     Describe(method) + " must look like 'static Json Handler(Json args)'.");
                    continue;
                }

                if (built.ContainsKey(attribute.Name))
                {
                    Debug.LogWarning("[UnityBridge] Command '" + attribute.Name + "' is declared more than once. " +
                                     Describe(method) + " is ignored.");
                    continue;
                }

                built[attribute.Name] = new Entry
                {
                    Name = attribute.Name,
                    Summary = attribute.Summary,
                    MainThread = attribute.MainThread,
                    Mutating = attribute.Mutating,
                    TimeoutMilliseconds = Mathf.Max(1000, attribute.TimeoutMilliseconds),
                    Method = method,
                    Args = method.GetCustomAttributes<BridgeArgAttribute>().ToArray()
                };
            }

            commands = built;
        }

        private static string Describe(MethodInfo method)
        {
            return (method.DeclaringType != null ? method.DeclaringType.FullName : "?") + "." + method.Name;
        }

        public static bool TryGet(string name, out Entry entry)
        {
            entry = null;
            if (string.IsNullOrEmpty(name)) return false;
            return Commands.TryGetValue(Normalise(name), out entry);
        }

        /// <summary>Accepts both <c>scene.open</c> and <c>scene open</c>, so a CLI can take either.</summary>
        public static string Normalise(string name)
        {
            return name == null ? null : name.Trim().Replace(' ', '.').Replace(':', '.');
        }

        public static List<Entry> All()
        {
            return Commands.Values.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static List<string> Suggest(string name, int limit)
        {
            string wanted = Normalise(name) ?? string.Empty;
            string group = wanted.Contains(".") ? wanted.Substring(0, wanted.IndexOf('.')) : wanted;

            return Commands.Keys
                .Select(key => new { key, score = Score(key, wanted, group) })
                .Where(candidate => candidate.score > 0)
                .OrderByDescending(candidate => candidate.score)
                .ThenBy(candidate => candidate.key, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .Select(candidate => candidate.key)
                .ToList();
        }

        private static int Score(string candidate, string wanted, string group)
        {
            if (string.IsNullOrEmpty(wanted)) return 1;
            if (candidate.StartsWith(wanted, StringComparison.OrdinalIgnoreCase)) return 100;
            if (candidate.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0) return 80;
            if (!string.IsNullOrEmpty(group) &&
                candidate.StartsWith(group + ".", StringComparison.OrdinalIgnoreCase)) return 50;

            string tail = wanted.Contains(".") ? wanted.Substring(wanted.LastIndexOf('.') + 1) : wanted;
            if (tail.Length >= 3 && candidate.IndexOf(tail, StringComparison.OrdinalIgnoreCase) >= 0) return 30;
            return 0;
        }
    }
}
