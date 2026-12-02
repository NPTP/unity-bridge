using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// Mirrors the Editor console to a newline delimited json file under Library/UnityBridge.
    /// <para>
    /// A file, rather than an in memory buffer, for two reasons: it survives the domain reloads that wipe
    /// static state, and a client can read it while the Editor is busy compiling and the command server
    /// is therefore unreachable. Compile errors land here too, which is what makes a recompile readable
    /// from outside.
    /// </para>
    /// <para>
    /// Unity's log callback fires on whatever thread logged, and console.read answers on a connection
    /// thread, so nothing here may touch a main thread only API. SessionState is read once, during Start,
    /// and the running sequence number is recovered from the file rather than from Editor state.
    /// </para>
    /// </summary>
    internal static class BridgeConsole
    {
        private const string SessionKey = "NPTP.UnityBridge.ConsoleSession";
        private const long MaximumFileBytes = 16 * 1024 * 1024;

        private static readonly object gate = new object();
        private static readonly List<Json> pending = new List<Json>();
        private static long sequence;
        private static string sessionId = string.Empty;
        private static bool started;

        /// <summary>Main thread only. Called once per domain load.</summary>
        public static void Start()
        {
            if (started) return;
            started = true;

            BridgeEnvironment.EnsureDirectories();

            // SessionState survives domain reloads but not an Editor restart, which is exactly the
            // lifetime the log file should have.
            string existing = SessionState.GetString(SessionKey, string.Empty);
            if (string.IsNullOrEmpty(existing))
            {
                existing = Guid.NewGuid().ToString("N");
                SessionState.SetString(SessionKey, existing);
                lock (gate)
                {
                    sessionId = existing;
                    sequence = 0;
                    TruncateFile();
                }
            }
            else
            {
                long recovered = RecoverSequenceFromFile();
                lock (gate)
                {
                    sessionId = existing;
                    sequence = recovered;
                }
            }

            Application.logMessageReceivedThreaded -= OnLogMessage;
            Application.logMessageReceivedThreaded += OnLogMessage;
        }

        /// <summary>Main thread only. Called before a reload and on quit.</summary>
        public static void Stop()
        {
            Application.logMessageReceivedThreaded -= OnLogMessage;
            Flush();
            started = false;
        }

        public static string SessionId
        {
            get
            {
                lock (gate) return sessionId;
            }
        }

        public static long Sequence
        {
            get
            {
                lock (gate) return sequence;
            }
        }

        private static void OnLogMessage(string message, string stackTrace, LogType type)
        {
            Json entry = Json.Object();

            lock (gate)
            {
                sequence++;
                entry.Set("seq", sequence);
            }

            entry.Set("t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            entry.Set("level", LevelName(type));
            entry.Set("message", message ?? string.Empty);
            if (!string.IsNullOrEmpty(stackTrace)) entry.Set("stack", stackTrace);

            lock (gate) pending.Add(entry);
        }

        public static string LevelName(LogType type)
        {
            switch (type)
            {
                case LogType.Error: return "error";
                case LogType.Assert: return "assert";
                case LogType.Warning: return "warning";
                case LogType.Exception: return "exception";
                default: return "log";
            }
        }

        /// <summary>Appends everything buffered since the last flush. Safe to call from any thread.</summary>
        public static void Flush()
        {
            List<Json> batch;
            lock (gate)
            {
                if (pending.Count == 0) return;
                batch = new List<Json>(pending);
                pending.Clear();
            }

            var builder = new StringBuilder(batch.Count * 160);
            foreach (Json entry in batch) builder.Append(entry.ToJson(false)).Append('\n');

            try
            {
                lock (gate)
                {
                    RotateIfNeeded();
                    File.AppendAllText(BridgeEnvironment.ConsoleLogPath, builder.ToString(), Encoding.UTF8);
                }
            }
            catch (Exception exception)
            {
                // Never let logging break the Editor.
                Debug.LogWarning("[UnityBridge] Could not write the console log: " + exception.Message);
            }
        }

        /// <summary>
        /// Reads entries with a sequence number above <paramref name="afterSequence"/>. Flushes first, so a
        /// caller always sees everything logged up to the moment of the call.
        /// </summary>
        public static Json Read(long afterSequence, int limit, HashSet<string> levels, string contains)
        {
            Flush();

            long highest = afterSequence;
            var kept = new List<Json>();

            try
            {
                foreach (Json entry in ReadEntries())
                {
                    long entrySequence = entry["seq"].AsLong();
                    if (entrySequence > highest) highest = entrySequence;
                    if (entrySequence <= afterSequence) continue;
                    if (levels != null && levels.Count > 0 && !levels.Contains(entry["level"].AsString("log")))
                        continue;
                    if (!string.IsNullOrEmpty(contains) &&
                        entry["message"].AsString(string.Empty)
                            .IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    kept.Add(entry);
                }
            }
            catch (Exception exception)
            {
                throw new BridgeCommandException("Could not read the console log: " + exception.Message);
            }

            Json entries = Json.Array();
            int skip = limit > 0 && kept.Count > limit ? kept.Count - limit : 0;
            for (int i = skip; i < kept.Count; i++) entries.Add(kept[i]);

            return Json.Object()
                .Set("entries", entries)
                .Set("returned", entries.Count)
                .Set("truncated", skip > 0)
                .Set("sequence", Math.Max(highest, Sequence))
                .Set("session", SessionId);
        }

        private static IEnumerable<Json> ReadEntries()
        {
            if (!File.Exists(BridgeEnvironment.ConsoleLogPath)) yield break;

            // ReadWrite sharing, because the Editor may be appending while a client reads.
            using (var stream = new FileStream(BridgeEnvironment.ConsoleLogPath, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    if (!Json.TryParse(line, out Json entry, out string _)) continue;
                    yield return entry;
                }
            }
        }

        public static void Clear()
        {
            lock (gate)
            {
                pending.Clear();
                TruncateFile();
            }
        }

        /// <summary>
        /// The highest sequence number already in the file. After a domain reload the static counter is
        /// gone, and restarting from zero would make a client's "everything after N" read the wrong range.
        /// </summary>
        private static long RecoverSequenceFromFile()
        {
            try
            {
                long highest = 0;
                foreach (Json entry in ReadEntries())
                {
                    long entrySequence = entry["seq"].AsLong();
                    if (entrySequence > highest) highest = entrySequence;
                }

                return highest;
            }
            catch
            {
                return 0;
            }
        }

        private static void TruncateFile()
        {
            try
            {
                File.WriteAllText(BridgeEnvironment.ConsoleLogPath, string.Empty, Encoding.UTF8);
            }
            catch
            {
                // Nothing useful to do: the next append recreates the file.
            }
        }

        /// <summary>Keeps the newest half when the log passes the cap, so a long session cannot fill the disk.</summary>
        private static void RotateIfNeeded()
        {
            try
            {
                var info = new FileInfo(BridgeEnvironment.ConsoleLogPath);
                if (!info.Exists || info.Length < MaximumFileBytes) return;

                string[] lines = File.ReadAllLines(BridgeEnvironment.ConsoleLogPath);
                int keepFrom = lines.Length / 2;
                var builder = new StringBuilder();
                for (int i = keepFrom; i < lines.Length; i++) builder.Append(lines[i]).Append('\n');
                File.WriteAllText(BridgeEnvironment.ConsoleLogPath, builder.ToString(), Encoding.UTF8);
            }
            catch
            {
                // Rotation is best effort.
            }
        }
    }
}
