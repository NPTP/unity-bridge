using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// The bridge's entry point: a loopback only, newline delimited json command server.
    /// <para>
    /// Raw TCP rather than HTTP on purpose. HttpListener on Windows goes through http.sys, which needs
    /// an administrator url reservation for anything but a handful of prefixes, and a tool that asks for
    /// elevation to start is a tool nobody keeps. A socket needs no such thing.
    /// </para>
    /// <para>
    /// One request is one line of json; one response is one line of json. A connection may carry any
    /// number of request and response pairs.
    /// </para>
    /// </summary>
    [InitializeOnLoad]
    internal static class BridgeServer
    {
        private const int MaximumRequestBytes = 32 * 1024 * 1024;
        private const string TokenKey = "NPTP.UnityBridge.Token";

        private static readonly object gate = new object();
        private static readonly List<TcpClient> clients = new List<TcpClient>();

        private static TcpListener listener;
        private static Thread acceptThread;
        private static volatile bool stopping;
        private static int port;
        private static string token;
        /// <summary>Time since this domain loaded, not since the Editor started: a reload resets it.</summary>
        private static readonly Stopwatch domainUptime = Stopwatch.StartNew();

        static BridgeServer()
        {
            // Runs on the main thread on load and after every domain reload.
            try
            {
                BridgeEnvironment.Capture();
                BridgeSettings.Capture();
                BridgeEnvironment.EnsureDirectories();
                BridgeEnvironment.WriteLauncher();
                BridgeConsole.Start();
                BridgeDispatcher.Start();
                BridgeCommandRegistry.Invalidate();
                // Build the registry here, on the main thread: discovery goes through TypeCache, and a
                // connection thread must never be the first to touch an Editor API.
                BridgeCommandRegistry.All();

                AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
                AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
                EditorApplication.quitting -= OnEditorQuitting;
                EditorApplication.quitting += OnEditorQuitting;

                if (BridgeSettings.Enabled) Start();
                else BridgeEnvironment.DeleteInstanceFile();
            }
            catch (Exception exception)
            {
                Debug.LogError("[UnityBridge] Failed to start: " + exception);
            }
        }

        public static bool IsRunning => listener != null && !stopping;
        public static int Port => port;
        public static string Token => token;

        public static void Start()
        {
            lock (gate)
            {
                if (listener != null) return;
                stopping = false;

                token = SessionState.GetString(TokenKey, string.Empty);
                if (string.IsNullOrEmpty(token))
                {
                    token = CreateToken();
                    SessionState.SetString(TokenKey, token);
                }

                int chosen = -1;
                for (int offset = 0; offset < BridgeEnvironment.PortScanRange; offset++)
                {
                    int candidate = BridgeEnvironment.BasePort + offset;
                    try
                    {
                        var attempt = new TcpListener(IPAddress.Loopback, candidate);
                        attempt.ExclusiveAddressUse = true;
                        attempt.Start();
                        listener = attempt;
                        chosen = candidate;
                        break;
                    }
                    catch (SocketException)
                    {
                        // Another Editor, or another process, already owns this port.
                    }
                }

                if (listener == null)
                {
                    Debug.LogError("[UnityBridge] No free port in " + BridgeEnvironment.BasePort + " to " +
                                   (BridgeEnvironment.BasePort + BridgeEnvironment.PortScanRange - 1) +
                                   ". The bridge is not listening.");
                    return;
                }

                port = chosen;
                WriteInstanceFile();

                acceptThread = new Thread(AcceptLoop)
                {
                    Name = "UnityBridge.Accept",
                    IsBackground = true
                };
                acceptThread.Start();

                if (BridgeSettings.LogLifecycle)
                    Debug.Log("[UnityBridge] Listening on 127.0.0.1:" + port + " for project '" +
                              BridgeEnvironment.ProjectName + "'.");
            }
        }

        public static void Stop()
        {
            lock (gate)
            {
                stopping = true;

                try
                {
                    listener?.Stop();
                }
                catch
                {
                    // Already torn down.
                }

                listener = null;

                foreach (TcpClient client in clients.ToArray()) CloseQuietly(client);
                clients.Clear();
            }

            BridgeEnvironment.DeleteInstanceFile();
        }

        public static void Restart()
        {
            Stop();
            Start();
        }

        private static void OnBeforeAssemblyReload()
        {
            // The domain is about to go, taking these threads with it. Release the port and the sockets
            // cleanly so the next load can bind the same port rather than drifting upward.
            BridgeDispatcher.Stop();
            BridgeConsole.Stop();
            Stop();
        }

        private static void OnEditorQuitting()
        {
            BridgeDispatcher.Stop();
            BridgeConsole.Stop();
            Stop();
        }

        private static void WriteInstanceFile()
        {
            BridgeEnvironment.EnsureDirectories();
            Json instance = Json.Object()
                .Set("bridgeVersion", BridgeEnvironment.Version)
                .Set("protocol", 1)
                .Set("port", port)
                .Set("token", token)
                .Set("pid", BridgeEnvironment.ProcessId)
                .Set("projectPath", BridgeEnvironment.ProjectRoot)
                .Set("projectName", BridgeEnvironment.ProjectName)
                .Set("unityVersion", BridgeEnvironment.UnityVersion)
                .Set("editorPath", BridgeEnvironment.EditorApplicationPath)
                .Set("startedAtUtc", DateTime.UtcNow.ToString("o"));
            BridgeEnvironment.AtomicWrite(BridgeEnvironment.InstanceFilePath, instance.ToJson(true));
        }

        private static string CreateToken()
        {
            var bytes = new byte[24];
            using (var random = new RNGCryptoServiceProvider()) random.GetBytes(bytes);
            return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static void AcceptLoop()
        {
            TcpListener current = listener;
            while (!stopping && current != null)
            {
                TcpClient client;
                try
                {
                    client = current.AcceptTcpClient();
                }
                catch (SocketException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (InvalidOperationException)
                {
                    break;
                }

                lock (gate)
                {
                    if (stopping)
                    {
                        CloseQuietly(client);
                        break;
                    }

                    clients.Add(client);
                }

                var thread = new Thread(() => ServeClient(client))
                {
                    Name = "UnityBridge.Client",
                    IsBackground = true
                };
                thread.Start();
            }
        }

        private static void ServeClient(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                client.LingerState = new LingerOption(false, 0);

                using (NetworkStream stream = client.GetStream())
                using (var reader = new StreamReader(stream, new UTF8Encoding(false), false, 8192))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 8192))
                {
                    writer.NewLine = "\n";
                    writer.AutoFlush = false;

                    while (!stopping)
                    {
                        string line = ReadLine(reader);
                        if (line == null) break;
                        if (line.Trim().Length == 0) continue;

                        string response = Handle(line);
                        writer.Write(response);
                        writer.Write('\n');
                        writer.Flush();
                    }
                }
            }
            catch (IOException)
            {
                // The client went away mid request, which is normal.
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception exception)
            {
                if (!stopping) Debug.LogWarning("[UnityBridge] Connection error: " + exception.Message);
            }
            finally
            {
                lock (gate) clients.Remove(client);
                CloseQuietly(client);
            }
        }

        private static string ReadLine(StreamReader reader)
        {
            var builder = new StringBuilder(256);
            while (true)
            {
                int next = reader.Read();
                if (next < 0) return builder.Length > 0 ? builder.ToString() : null;
                if (next == '\n') return builder.ToString();
                if (next == '\r') continue;
                builder.Append((char)next);
                if (builder.Length > MaximumRequestBytes)
                    throw new IOException("Request exceeded " + MaximumRequestBytes + " bytes.");
            }
        }

        private static string Handle(string line)
        {
            string requestId = null;
            try
            {
                if (!Json.TryParse(line, out Json request, out string parseError))
                    return Failure(null, "badRequest", "Request is not valid json: " + parseError).ToJson();

                requestId = request["id"].AsString();

                if (!request.IsObject)
                    return Failure(requestId, "badRequest", "Request must be a json object.").ToJson();

                string suppliedToken = request["token"].AsString();
                if (!string.IsNullOrEmpty(token) && suppliedToken != token)
                    return Failure(requestId, "unauthorised",
                        "Missing or wrong token. Read it from Library/UnityBridge/instance.json.").ToJson();

                string name = BridgeCommandRegistry.Normalise(request["command"].AsString());
                if (string.IsNullOrEmpty(name))
                    return Failure(requestId, "badRequest", "Request has no 'command'.").ToJson();

                if (!BridgeCommandRegistry.TryGet(name, out BridgeCommandRegistry.Entry entry))
                {
                    Json failure = Failure(requestId, "unknownCommand", "No command named '" + name +
                                                                        "'. Run 'bridge.commands' for the full list.");
                    failure["error"].Set("suggestions",
                        Json.FromStrings(BridgeCommandRegistry.Suggest(name, 8)));
                    return failure.ToJson();
                }

                Json args = request["args"];
                if (!args.IsObject) args = Json.Object();

                int timeout = request["timeoutMs"].AsInt(entry.TimeoutMilliseconds);
                if (timeout <= 0) timeout = entry.TimeoutMilliseconds;

                var stopwatch = Stopwatch.StartNew();
                Json result;

                if (entry.MainThread)
                {
                    if (!BridgeDispatcher.TryRun(() => entry.Invoke(args), timeout, out result,
                            out BridgeFailure failure))
                        return Failure(requestId, ExplainShortTimeout(failure, entry, timeout)).ToJson();
                }
                else
                {
                    try
                    {
                        result = entry.Invoke(args);
                    }
                    catch (Exception exception)
                    {
                        return Failure(requestId, BridgeFailure.FromException(exception)).ToJson();
                    }
                }

                stopwatch.Stop();
                Json response = Json.Object()
                    .Set("ok", true)
                    .Set("command", entry.Name)
                    .Set("durationMs", stopwatch.ElapsedMilliseconds);
                if (requestId != null) response.Set("id", requestId);

                Json unknownArgs = UnknownArguments(entry, args);
                if (unknownArgs != null) response.Set("warnings", unknownArgs);

                response.Set("result", result ?? Json.Null);
                return response.ToJson();
            }
            catch (Exception exception)
            {
                BridgeFailure failure = BridgeFailure.FromException(exception);
                failure.Kind = "internal";
                return Failure(requestId, failure).ToJson();
            }
        }

        /// <summary>
        /// An argument the command never reads is silently dropped, so a wrong name does not fail --
        /// it answers something plausible for a question nobody asked. Name them instead. This warns
        /// rather than refuses, because a command may read an argument it has not declared.
        /// </summary>
        private static Json UnknownArguments(BridgeCommandRegistry.Entry entry, Json args)
        {
            if (args == null || !args.IsObject || entry.Args == null || entry.Args.Length == 0) return null;

            var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (BridgeArgAttribute arg in entry.Args) declared.Add(arg.Name);

            Json warnings = null;
            foreach (string key in args.Keys)
            {
                if (declared.Contains(key)) continue;

                warnings = warnings ?? Json.Array();
                warnings.Add(Json.String("'" + key + "' is not an argument of " + entry.Name +
                                         " and was ignored. It takes: " + string.Join(", ", declared) + "."));
            }

            return warnings;
        }

        /// <summary>
        /// A caller's timeout overrides the command's own, so a short one can give up on work that is
        /// still running -- a player build being the obvious case. Say so, rather than leaving the
        /// caller to conclude the command is broken.
        /// </summary>
        private static BridgeFailure ExplainShortTimeout(BridgeFailure failure, BridgeCommandRegistry.Entry entry,
            int requestedTimeout)
        {
            if (failure == null || failure.Kind != "timeout" || requestedTimeout >= entry.TimeoutMilliseconds)
                return failure;

            return new BridgeFailure("timeout",
                failure.Message + " Note that " + entry.Name + " allows itself up to " +
                entry.TimeoutMilliseconds + "ms, so it was the caller's shorter limit that gave up here and " +
                "the work may still be running. Retry with a longer timeout.",
                Json.Object()
                    .Set("command", entry.Name)
                    .Set("requestedTimeoutMs", requestedTimeout)
                    .Set("declaredTimeoutMs", entry.TimeoutMilliseconds));
        }

        private static Json Failure(string requestId, BridgeFailure failure)
        {
            Json response = Json.Object().Set("ok", false);
            if (requestId != null) response.Set("id", requestId);
            response.Set("error", failure.ToJson());
            return response;
        }

        private static Json Failure(string requestId, string kind, string message)
        {
            return Failure(requestId, new BridgeFailure(kind, message));
        }

        private static void CloseQuietly(TcpClient client)
        {
            try
            {
                client.Close();
            }
            catch
            {
                // Nothing useful to do.
            }
        }

        public static Json DescribeServer()
        {
            int connections;
            lock (gate) connections = clients.Count;

            return Json.Object()
                .Set("running", IsRunning)
                .Set("port", port)
                .Set("pid", BridgeEnvironment.ProcessId)
                .Set("bridgeVersion", BridgeEnvironment.Version)
                .Set("domainUptimeSeconds", Math.Round(domainUptime.Elapsed.TotalSeconds, 1))
                .Set("dispatcherTicks", BridgeDispatcher.Ticks)
                .Set("connections", connections);
        }
    }
}
