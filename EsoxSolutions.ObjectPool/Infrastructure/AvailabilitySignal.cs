namespace EsoxSolutions.ObjectPool.Infrastructure
{
    /// <summary>
    /// A versioned availability notification primitive for coordinating async waiters
    /// without accumulating stale signals from historical returns.
    /// </summary>
    internal sealed class AvailabilitySignal : IDisposable
    {
        private readonly object _lock = new();
        private readonly LinkedList<TaskCompletionSource<bool>> _waiters = new();
        private long _version;
        private bool _disposed;

        /// <summary>
        /// Captures the current availability version before attempting an acquisition.
        /// </summary>
        public long CaptureVersion() => Interlocked.Read(ref _version);

        /// <summary>
        /// Advances the availability version and wakes any currently waiting callers.
        /// Does not accumulate signals for future callers.
        /// </summary>
        public void Signal()
        {
            TaskCompletionSource<bool>? singleWaiter = null;
            List<TaskCompletionSource<bool>>? multipleWaiters = null;

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                Interlocked.Increment(ref _version);
                DrainWaitersLocked(ref singleWaiter, ref multipleWaiters);
            }

            CompleteWaiters(singleWaiter, multipleWaiters, result: true);
        }

        /// <summary>
        /// Waits until the availability version advances past <paramref name="observedVersion"/>,
        /// the signal is disposed, or <paramref name="cancellationToken"/> is cancelled.
        /// </summary>
        public async Task WaitAsync(long observedVersion, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            LinkedListNode<TaskCompletionSource<bool>> node;
            TaskCompletionSource<bool> tcs;

            lock (_lock)
            {
                if (_disposed || Interlocked.Read(ref _version) != observedVersion)
                {
                    return;
                }

                tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                node = _waiters.AddLast(tcs);
            }

            using var registration = cancellationToken.Register(static (state, token) =>
            {
                var (signal, waiterNode) = ((AvailabilitySignal, LinkedListNode<TaskCompletionSource<bool>>))state!;
                var removed = false;

                lock (signal._lock)
                {
                    if (waiterNode.List == signal._waiters)
                    {
                        signal._waiters.Remove(waiterNode);
                        removed = true;
                    }
                }

                if (removed)
                {
                    waiterNode.Value.TrySetCanceled(token);
                }
            }, (this, node));

            await tcs.Task.ConfigureAwait(false);
        }

        /// <summary>
        /// Disposes the signal and wakes any currently waiting callers so they can observe disposal.
        /// </summary>
        public void Dispose()
        {
            TaskCompletionSource<bool>? singleWaiter = null;
            List<TaskCompletionSource<bool>>? multipleWaiters = null;

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                Interlocked.Increment(ref _version);
                DrainWaitersLocked(ref singleWaiter, ref multipleWaiters);
            }

            CompleteWaiters(singleWaiter, multipleWaiters, result: false);
        }

        private void DrainWaitersLocked(
            ref TaskCompletionSource<bool>? singleWaiter,
            ref List<TaskCompletionSource<bool>>? multipleWaiters)
        {
            var count = _waiters.Count;
            if (count == 0)
            {
                return;
            }

            if (count == 1)
            {
                singleWaiter = _waiters.First!.Value;
            }
            else
            {
                multipleWaiters = new List<TaskCompletionSource<bool>>(count);
                for (var node = _waiters.First; node != null; node = node.Next)
                {
                    multipleWaiters.Add(node.Value);
                }
            }

            _waiters.Clear();
        }

        private static void CompleteWaiters(
            TaskCompletionSource<bool>? singleWaiter,
            List<TaskCompletionSource<bool>>? multipleWaiters,
            bool result)
        {
            if (singleWaiter != null)
            {
                singleWaiter.TrySetResult(result);
            }
            else if (multipleWaiters != null)
            {
                foreach (var waiter in multipleWaiters)
                {
                    waiter.TrySetResult(result);
                }
            }
        }
    }
}
