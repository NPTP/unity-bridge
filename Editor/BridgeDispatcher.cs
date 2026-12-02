using System;
using System.Collections.Generic;
using System.Threading;
using UnityEditor;

namespace NPTP.UnityBridge
{
    /// <summary>
    /// Marshals work from the server's connection threads onto the Editor main thread.
    /// <para>
    /// Almost every Unity API is main thread only, so a connection thread never touches one directly: it
    /// queues a delegate here and blocks until the Editor's update loop runs it.
    /// </para>
    /// </summary>
    internal static class BridgeDispatcher
    {
        private sealed class WorkItem
        {
            public Func<Json> Work;
            public Json Result;
            public BridgeFailure Failure;
            public readonly ManualResetEventSlim Completed = new ManualResetEventSlim(false);
        }

        private static readonly object gate = new object();
        private static readonly Queue<WorkItem> queue = new Queue<WorkItem>();
        private static int mainThreadId;
        private static bool running;
        private static long ticks;

        public static void Start()
        {
            mainThreadId = Thread.CurrentThread.ManagedThreadId;
            lock (gate) running = true;
            EditorApplication.update -= Pump;
            EditorApplication.update += Pump;
        }

        public static void Stop()
        {
            EditorApplication.update -= Pump;
            lock (gate) running = false;
            FailPending("The Editor is reloading its assemblies. Reconnect and retry once it is ready.");
        }

        /// <summary>Counts update ticks, so a client can tell a slow Editor from a frozen one.</summary>
        public static long Ticks => Interlocked.Read(ref ticks);

        public static bool IsMainThread => Thread.CurrentThread.ManagedThreadId == mainThreadId;

        /// <summary>
        /// Queues <paramref name="work"/> for the main thread and blocks until it finishes, times out, or
        /// the domain starts reloading underneath it.
        /// </summary>
        public static bool TryRun(Func<Json> work, int timeoutMilliseconds, out Json result,
            out BridgeFailure failure)
        {
            if (IsMainThread)
            {
                // Already on the main thread, so run inline rather than deadlocking on our own queue.
                try
                {
                    result = work();
                    failure = null;
                    return true;
                }
                catch (Exception exception)
                {
                    result = null;
                    failure = BridgeFailure.FromException(exception);
                    return false;
                }
            }

            var item = new WorkItem { Work = work };

            lock (gate)
            {
                if (!running)
                {
                    result = null;
                    failure = new BridgeFailure("editorBusy",
                        "The bridge dispatcher is not running, so the Editor is reloading. Retry shortly.");
                    return false;
                }

                queue.Enqueue(item);
            }

            if (!item.Completed.Wait(timeoutMilliseconds))
            {
                Withdraw(item);
                result = null;
                failure = new BridgeFailure("timeout",
                    "Timed out after " + timeoutMilliseconds + "ms waiting for the Editor main thread. The " +
                    "Editor may be compiling, importing, showing a modal dialog, or minimised and barely ticking. " +
                    "Check console.read and editor.status, or call editor.focus.");
                return false;
            }

            if (item.Failure != null)
            {
                result = null;
                failure = item.Failure;
                return false;
            }

            result = item.Result;
            failure = null;
            return true;
        }

        private static void Withdraw(WorkItem item)
        {
            lock (gate)
            {
                // Best effort removal, so an abandoned item does not run later against changed state.
                var remaining = new Queue<WorkItem>();
                while (queue.Count > 0)
                {
                    WorkItem queued = queue.Dequeue();
                    if (!ReferenceEquals(queued, item)) remaining.Enqueue(queued);
                }

                while (remaining.Count > 0) queue.Enqueue(remaining.Dequeue());
            }
        }

        private static void Pump()
        {
            Interlocked.Increment(ref ticks);
            BridgeConsole.Flush();

            while (true)
            {
                WorkItem item;
                lock (gate)
                {
                    if (queue.Count == 0) return;
                    item = queue.Dequeue();
                }

                try
                {
                    item.Result = item.Work();
                }
                catch (Exception exception)
                {
                    item.Failure = BridgeFailure.FromException(exception);
                }
                finally
                {
                    item.Completed.Set();
                }
            }
        }

        private static void FailPending(string message)
        {
            lock (gate)
            {
                while (queue.Count > 0)
                {
                    WorkItem item = queue.Dequeue();
                    item.Failure = new BridgeFailure("editorBusy", message);
                    item.Completed.Set();
                }
            }
        }
    }
}
