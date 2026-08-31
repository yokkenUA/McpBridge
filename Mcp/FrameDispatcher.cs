// <copyright file="FrameDispatcher.cs" company="yokkenUA">
// Copyright (c) yokkenUA. All rights reserved.
// </copyright>

namespace McpBridge.Mcp
{
    using System;
    using System.Collections.Concurrent;
    using System.Threading;

    /// <summary>
    ///     Marshals work from HTTP worker threads onto GameHelper's render thread.
    ///     GameHelper mutates its parsed RemoteObjects per frame, so anything touching
    ///     <c>Core.States</c> must run inside a frame; raw memory reads do not.
    /// </summary>
    internal sealed class FrameDispatcher
    {
        private readonly ConcurrentQueue<WorkItem> queue = new();

        /// <summary>Runs <paramref name="work"/> on the render thread and waits for its result.</summary>
        /// <typeparam name="T">Result type.</typeparam>
        /// <param name="work">Work to run inside a frame.</param>
        /// <param name="timeoutMs">How long to wait before giving up.</param>
        /// <returns>The value produced by <paramref name="work"/>.</returns>
        public T Invoke<T>(Func<T> work, int timeoutMs)
        {
            var item = new WorkItem(() => work());
            this.queue.Enqueue(item);

            if (!item.Done.Wait(timeoutMs))
            {
                item.Cancelled = true;
                throw new TimeoutException(
                    $"the game thread did not pick the request up within {timeoutMs} ms " +
                    "(is GameHelper minimised, paused, or the plugin disabled?)");
            }

            if (item.Error != null)
            {
                throw new InvalidOperationException(item.Error.Message, item.Error);
            }

            return (T)item.Result;
        }

        /// <summary>Drains the queue. Call once per frame from the render thread.</summary>
        /// <param name="budgetMs">Upper bound on time spent draining in this frame.</param>
        public void Pump(int budgetMs)
        {
            var started = Environment.TickCount64;
            while (this.queue.TryDequeue(out var item))
            {
                if (!item.Cancelled)
                {
                    item.Run();
                }

                if (Environment.TickCount64 - started > budgetMs)
                {
                    break;
                }
            }
        }

        /// <summary>Fails every pending request (plugin shutting down).</summary>
        public void CancelAll()
        {
            while (this.queue.TryDequeue(out var item))
            {
                item.Fail(new InvalidOperationException("McpBridge is shutting down."));
            }
        }

        private sealed class WorkItem
        {
            private readonly Func<object> work;

            public WorkItem(Func<object> work)
            {
                this.work = work;
            }

            public ManualResetEventSlim Done { get; } = new(false);

            public object Result { get; private set; }

            public Exception Error { get; private set; }

            public bool Cancelled { get; set; }

            public void Run()
            {
                try
                {
                    this.Result = this.work();
                }
                catch (Exception ex)
                {
                    this.Error = ex;
                }
                finally
                {
                    this.Done.Set();
                }
            }

            public void Fail(Exception ex)
            {
                this.Error = ex;
                this.Done.Set();
            }
        }
    }
}
