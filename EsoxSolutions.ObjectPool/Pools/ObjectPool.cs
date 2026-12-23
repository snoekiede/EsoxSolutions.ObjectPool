using EsoxSolutions.ObjectPool.Exceptions;
using EsoxSolutions.ObjectPool.Interfaces;
using EsoxSolutions.ObjectPool.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using EsoxSolutions.ObjectPool.Constants;
using EsoxSolutions.ObjectPool.Metrics;
using EsoxSolutions.ObjectPool.Infrastructure;
using EsoxSolutions.ObjectPool.Policies;

namespace EsoxSolutions.ObjectPool.Pools
{
    /// <summary>
    /// A threadsafe generic object pool
    /// </summary>
    /// <typeparam name="T">The type of object to be stored in the object pool</typeparam>
    public class ObjectPool<T> : IObjectPool<T>, IPoolHealth, IPoolMetrics, IDisposable, IAsyncDisposable where T : notnull
    {
        /// <summary>
        /// The pooling policy managing storage and retrieval order of available objects
        /// </summary>
        protected readonly IPoolingPolicy<T> PoolingPolicy;
        
        /// <summary>
        /// A concurrent dictionary of active objects mapped to their active lease identifiers for O(1) ownership validation.
        /// </summary>
        protected ConcurrentDictionary<T, long> ActiveObjects;

        /// <summary>
        /// Monotonic generator for globally unique, non-zero lease identifiers.
        /// </summary>
        private static long s_nextLeaseId;

        /// <summary>
        /// Lock-free counter of currently active objects, avoiding full-table locks on <see cref="ActiveObjects"/>.Count.
        /// </summary>
        private int _activeCount;

        /// <summary>
        /// Tracks in-flight return and idle-object disposal operations so shutdown cannot finalize
        /// while cleanup hooks or async disposal are still executing.
        /// </summary>
        private int _pendingCleanupCount;

        /// <summary>
        /// Gets the current number of active (checked-out) objects in O(1) without locking the active dictionary.
        /// </summary>
        protected int ActiveObjectCount => Volatile.Read(ref _activeCount);

        /// <summary>
        /// Atomically limits the number of active objects, including objects being created.
        /// </summary>
        protected readonly SemaphoreSlim ActiveObjectSlots;

        /// <summary>
        /// Pool statistics
        /// </summary>
        protected PoolStatistics statistics = new();

        /// <summary>
        /// Pool configuration
        /// </summary>
        protected readonly PoolConfiguration Configuration;

        /// <summary>
        /// Logger instance
        /// </summary>
        protected readonly ILogger? Logger;

        /// <summary>
        /// Signals waiting callers that a pooled resource has become available without accumulating stale signals.
        /// </summary>
        private readonly AvailabilitySignal _availabilitySignal = new();

        /// <summary>
        /// Signals waiting callers that an active concurrency slot has been released without accumulating stale signals.
        /// </summary>
        private readonly AvailabilitySignal _slotAvailabilitySignal = new();

        /// <summary>
        /// Atomic lifecycle state backing field (<see cref="PoolLifecycleState"/>).
        /// </summary>
        private int _lifecycleState = (int)PoolLifecycleState.Running;

        /// <summary>
        /// Completed once all active objects have been drained and the pool transitions to <see cref="PoolLifecycleState.Disposed"/>.
        /// </summary>
        private readonly TaskCompletionSource<bool> _drainCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Gets the current lifecycle state of the pool.
        /// </summary>
        public PoolLifecycleState LifecycleState => (PoolLifecycleState)Volatile.Read(ref _lifecycleState);

        /// <summary>
        /// Indicates whether the pool is no longer accepting new acquisitions (<see cref="PoolLifecycleState.Draining"/> or <see cref="PoolLifecycleState.Disposed"/>).
        /// </summary>
        protected bool Disposed => LifecycleState != PoolLifecycleState.Running;
        
        /// <summary>
        /// Constructor for the object pool
        /// </summary>
        /// <param name="initialObjects">The list of initialized objects. The number of available objects does not change during the lifetime of the object-pool.</param>
        public ObjectPool(List<T> initialObjects) : this(initialObjects, new PoolConfiguration(), (ILogger?)null)
        {
        }

        /// <summary>
        /// Constructor for the object pool with configuration
        /// </summary>
        /// <param name="initialObjects">The list of initialized objects</param>
        /// <param name="configuration">Pool configuration options</param>
        /// <param name="logger">Logger instance</param>
        public ObjectPool(List<T> initialObjects, PoolConfiguration? configuration, ILogger<ObjectPool<T>>? logger = null)
            : this(initialObjects, configuration, (ILogger?)logger)
        {
        }

        /// <summary>
        /// Protected constructor allowing derived pools to supply their own typed logger
        /// </summary>
        /// <param name="initialObjects">The list of initialized objects</param>
        /// <param name="configuration">Pool configuration options</param>
        /// <param name="logger">Logger instance</param>
        protected ObjectPool(List<T> initialObjects, PoolConfiguration? configuration, ILogger? logger)
        {
            ArgumentNullException.ThrowIfNull(initialObjects);

            var sourceConfiguration = configuration ?? new PoolConfiguration();
            sourceConfiguration.Validate();
            this.Configuration = sourceConfiguration.CreateSnapshot();
            this.Logger = logger;

            if (initialObjects.Count > this.Configuration.MaxPoolSize)
            {
                throw new ArgumentException(string.Format(PoolConstants.Messages.InitialObjectsExceedMaxFormat, 
                    initialObjects.Count, this.Configuration.MaxPoolSize));
            }

            this.ActiveObjects = new ConcurrentDictionary<T, long>(ReferenceOrValueEqualityComparer<T>.Instance);
            this.ActiveObjectSlots = new SemaphoreSlim(this.Configuration.MaxActiveObjects, this.Configuration.MaxActiveObjects);

            var prioritySelector = ResolvePrioritySelector(this.Configuration);
            this.PoolingPolicy = PoolingPolicyFactory.Create(this.Configuration.PoolingPolicyType, prioritySelector);

            foreach (var obj in initialObjects)
            {
                this.PoolingPolicy.Add(obj);
            }

            logger?.LogInformation(PoolConstants.Messages.ObjectpoolCreatedWithInitialcountObjectsMaxpoolsizeMaxactive,
                initialObjects.Count, this.Configuration.MaxPoolSize, this.Configuration.MaxActiveObjects);
        }

        private static Func<T, int>? ResolvePrioritySelector(PoolConfiguration configuration)
        {
            if (configuration.PrioritySelector is Func<T, int> typedSelector)
            {
                return typedSelector;
            }

            if (configuration.PrioritySelector is Func<object, int> objectSelector)
            {
                return item => objectSelector(item);
            }

            return null;
        }

        /// <summary>
        /// Returns an object from the pool. If no objects are available, an exception is thrown.
        /// </summary>
        /// <returns>A PoolModel object</returns>
        /// <exception cref="NoObjectsInPoolException">Raised when no object could be found</exception>
        public virtual PoolModel<T> GetObject()
        {
            if (Disposed) throw new ObjectDisposedException(GetType().Name);

            Logger?.LogDebug(PoolConstants.Messages.AttemptingToGetObjectFromPoolAvailableCount, PoolingPolicy.Count);

            if (!TryAcquireActiveSlot())
            {
                if (Disposed) throw new ObjectDisposedException(GetType().Name);
                Logger?.LogWarning(PoolConstants.Messages.MaxActiveLimitFormat, Configuration.MaxActiveObjects);
                throw new InvalidOperationException(string.Format(PoolConstants.Messages.MaxActiveLimitFormat, 
                    Configuration.MaxActiveObjects));
            }

            var succeeded = false;
            try
            {
                if (!this.PoolingPolicy.TryTake(out var result) || result is null)
                {
                    if (Disposed) throw new ObjectDisposedException(GetType().Name);
                    statistics.IncrementPoolEmpty();
                    Logger?.LogWarning(PoolConstants.Messages.PoolEmpty);
                    throw new NoObjectsInPoolException(PoolConstants.Messages.NoObjectsAvailable);
                }

                var leaseId = NextLeaseId();
                if (!TryRegisterActiveLease(result, leaseId))
                {
                    this.PoolingPolicy.Add(result);
                    throw new InvalidOperationException("The object could not be registered as active.");
                }

                if (LifecycleState != PoolLifecycleState.Running)
                {
                    if (TryRemoveActiveLease(result, leaseId))
                    {
                        DisposeObject(result);
                    }

                    TryFinalizeDrain();
                    throw new ObjectDisposedException(GetType().Name);
                }

                OnObjectAcquired(result);
                UpdateStatisticsOnRetrieve();
                succeeded = true;

                Logger?.LogDebug(PoolConstants.Messages.ObjectRetrievedFromPoolActiveAvailable,
                    ActiveObjectCount, PoolingPolicy.Count);

                return CreatePoolModel(result, leaseId);
            }
            finally
            {
                if (!succeeded)
                {
                    ReleaseActiveSlotSafe();
                }
            }
        }

        /// <summary>
        /// Describes why a non-blocking acquisition attempt did not return an object.
        /// </summary>
        protected enum AcquireFailureReason
        {
            /// <summary>
            /// Acquisition succeeded.
            /// </summary>
            None = 0,

            /// <summary>
            /// The pool is draining or disposed.
            /// </summary>
            Disposed = 1,

            /// <summary>
            /// No concurrency slot was available (<see cref="PoolConfiguration.MaxActiveObjects"/> reached).
            /// </summary>
            NoCapacity = 2,

            /// <summary>
            /// A concurrency slot was available, but no suitable resource could be obtained.
            /// </summary>
            NoResource = 3,

            /// <summary>
            /// Object creation via a derived pool's factory failed.
            /// </summary>
            FactoryFailure = 4,

            /// <summary>
            /// Acquisition was rejected because the circuit breaker is open.
            /// </summary>
            CircuitBreakerOpen = 5
        }

        /// <summary>
        /// Try to get an object from the pool without throwing an exception
        /// </summary>
        /// <param name="poolModel">The pool model if successful</param>
        /// <returns>True if an object was retrieved, false otherwise</returns>
        public virtual bool TryGetObject(out PoolModel<T>? poolModel) =>
            TryAcquireForAsync(out poolModel, out _) == AcquireFailureReason.None;

        /// <summary>
        /// Attempts a non-blocking acquisition and reports the specific reason for failure so
        /// asynchronous callers can either propagate failures immediately or wait on the appropriate availability signal.
        /// </summary>
        protected virtual AcquireFailureReason TryAcquireForAsync(out PoolModel<T>? poolModel, out Exception? failureException)
        {
            failureException = null;

            if (Disposed)
            {
                poolModel = null;
                return AcquireFailureReason.Disposed;
            }

            if (!TryAcquireActiveSlot())
            {
                Logger?.LogDebug(PoolConstants.Messages.CannotGetObjectActiveObjectsLimitMaxactiveReached, Configuration.MaxActiveObjects);
                poolModel = null;
                return Disposed ? AcquireFailureReason.Disposed : AcquireFailureReason.NoCapacity;
            }

            var succeeded = false;
            try
            {
                if (!this.PoolingPolicy.TryTake(out var result) || result is null)
                {
                    if (!Disposed)
                    {
                        statistics.IncrementPoolEmpty();
                    }
                    Logger?.LogDebug(PoolConstants.Messages.NoAvailableObjects);
                    poolModel = null;
                    return Disposed ? AcquireFailureReason.Disposed : AcquireFailureReason.NoResource;
                }

                var leaseId = NextLeaseId();
                if (!TryRegisterActiveLease(result, leaseId))
                {
                    this.PoolingPolicy.Add(result);
                    poolModel = null;
                    return AcquireFailureReason.NoResource;
                }

                if (LifecycleState != PoolLifecycleState.Running)
                {
                    if (TryRemoveActiveLease(result, leaseId))
                    {
                        DisposeObject(result);
                    }

                    TryFinalizeDrain();
                    poolModel = null;
                    return AcquireFailureReason.Disposed;
                }

                OnObjectAcquired(result);
                UpdateStatisticsOnRetrieve();

                poolModel = CreatePoolModel(result, leaseId);
                succeeded = true;
                Logger?.LogDebug(PoolConstants.Messages.ObjectRetrievedSuccessfullyActiveAvailable,
                    ActiveObjectCount, PoolingPolicy.Count);
                return AcquireFailureReason.None;
            }
            finally
            {
                if (!succeeded)
                {
                    ReleaseActiveSlotSafe();
                }
            }
        }

        /// <summary>
        /// Invoked when a pooled object is acquired for use.
        /// </summary>
        /// <param name="item">The acquired object.</param>
        protected virtual void OnObjectAcquired(T item)
        {
        }

        /// <summary>
        /// Invoked when a new pooled object is created by a derived pool.
        /// </summary>
        /// <param name="item">The newly created object.</param>
        protected virtual void OnObjectCreated(T item)
        {
        }

        /// <summary>
        /// Asynchronously invoked when a new pooled object is created by a derived pool.
        /// </summary>
        /// <param name="item">The newly created object.</param>
        protected virtual ValueTask OnObjectCreatedAsync(T item)
        {
            OnObjectCreated(item);
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Invoked when an active object is returned to the pool, prior to validation and re-pooling.
        /// </summary>
        /// <param name="item">The returned object.</param>
        protected virtual void OnObjectReturned(T item)
        {
        }

        /// <summary>
        /// Asynchronously invoked when an active object is returned to the pool, prior to validation and re-pooling.
        /// </summary>
        /// <param name="item">The returned object.</param>
        protected virtual ValueTask OnObjectReturnedAsync(T item)
        {
            OnObjectReturned(item);
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Invoked when a returned object fails validation before being discarded.
        /// </summary>
        /// <param name="item">The object that failed validation.</param>
        protected virtual void OnObjectValidationFailed(T item)
        {
        }

        /// <summary>
        /// Invoked immediately before a validated object is inserted back into the pooling policy.
        /// </summary>
        /// <param name="item">The object about to be re-pooled.</param>
        protected virtual void OnBeforeRePool(T item)
        {
        }

        /// <summary>
        /// Invoked when a returned object is discarded instead of re-pooled (e.g., draining, failed validation, or capacity exceeded).
        /// </summary>
        /// <param name="item">The discarded object.</param>
        protected virtual void OnObjectDiscarded(T item)
        {
        }

        private bool ValidateForReturnSync(T item)
        {
            if (!Configuration.HasSyncValidator)
            {
                return true;
            }

            try
            {
                return Configuration.ValidateSync(item);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger?.LogError(ex, "Validation function threw; discarding object");
                return false;
            }
        }

        private async ValueTask<bool> ValidateForReturnAsync(T item)
        {
            if (Configuration.HasAsyncValidator)
            {
                try
                {
                    return await Configuration.ValidateAsync(item).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Logger?.LogError(ex, "Async validation function threw; discarding object");
                    return false;
                }
            }

            return ValidateForReturnSync(item);
        }

        private ValueTask DisposeDiscardedAsync(T item)
        {
            if (Configuration.UseAsyncDisposal)
            {
                return DisposeObjectAsync(item);
            }

            DisposeObject(item);
            return ValueTask.CompletedTask;
        }

        /// <summary>
        /// Returns an object to the pool. If the object is not in the pool, an exception is thrown.
        /// </summary>
        /// <param name="obj">The object to be returned</param>
        /// <exception cref="NoObjectsInPoolException">Raised if the object was not in the active objects list</exception>
        public virtual void ReturnObject(PoolModel<T> obj)
        {
            ArgumentNullException.ThrowIfNull(obj);
            if (LifecycleState == PoolLifecycleState.Disposed) throw new ObjectDisposedException(GetType().Name);

            var unwrapped = obj.Unwrap();

            // Register this return operation before releasing the active lease so concurrent
            // ShutdownAsync / DisposeAsync cannot finalize while return hooks or disposal are still running.
            Interlocked.Increment(ref _pendingCleanupCount);
            var leaseReleased = false;
            var resourceHandled = false;

            try
            {
                // Atomically validate pool ownership and lease identity before accepting the return.
                // A rejected lease must NOT be marked returned so its true owning pool can still reclaim it.
                if (!TryReleaseActiveLease(obj, unwrapped))
                {
                    Logger?.LogWarning(PoolConstants.Messages.ObjectNotInActiveList);
                    throw new NoObjectsInPoolException(PoolConstants.Messages.ObjectNotInPool);
                }

                leaseReleased = true;
                ReleaseActiveSlotSafe();
                OnObjectReturned(unwrapped);

                // If the pool is draining or disposed, dispose the returned object instead of re-pooling it.
                if (LifecycleState != PoolLifecycleState.Running)
                {
                    resourceHandled = true;
                    OnObjectDiscarded(unwrapped);
                    DisposeObject(unwrapped);
                    UpdateStatisticsOnReturn();
                    return;
                }

                if (!ValidateForReturnSync(unwrapped))
                {
                    Logger?.LogWarning(PoolConstants.Messages.ValidationFailed);
                    resourceHandled = true;
                    OnObjectValidationFailed(unwrapped);
                    OnObjectDiscarded(unwrapped);
                    DisposeObject(unwrapped);
                    SignalAvailability();
                    UpdateStatisticsOnReturn();
                    return;
                }

                OnBeforeRePool(unwrapped);

                // Atomically check capacity and re-pool
                if (!this.PoolingPolicy.TryAdd(unwrapped, Configuration.MaxPoolSize))
                {
                    Logger?.LogDebug(PoolConstants.Messages.PoolAtMaxSize);
                    resourceHandled = true;
                    OnObjectDiscarded(unwrapped);
                    DisposeObject(unwrapped);
                    SignalAvailability();
                    UpdateStatisticsOnReturn();
                    return;
                }

                resourceHandled = true;

                if (LifecycleState != PoolLifecycleState.Running)
                {
                    DrainIdleObjectsSync();
                    UpdateStatisticsOnReturn();
                    return;
                }

                SignalAvailability();
                UpdateStatisticsOnReturn();

                Logger?.LogDebug(PoolConstants.Messages.ObjectReturnedToPoolActiveAvailable,
                    ActiveObjectCount, PoolingPolicy.Count);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (leaseReleased && !resourceHandled)
                {
                    resourceHandled = true;
                    Logger?.LogError(ex, "Error while returning object to pool; discarding resource");
                    OnObjectDiscarded(unwrapped);
                    DisposeObject(unwrapped);
                    if (LifecycleState == PoolLifecycleState.Running)
                    {
                        SignalAvailability();
                    }
                    UpdateStatisticsOnReturn();
                }

                throw;
            }
            finally
            {
                if (leaseReleased)
                {
                    obj.MarkReturned();
                }

                if (Interlocked.Decrement(ref _pendingCleanupCount) == 0)
                {
                    TryFinalizeDrain();
                }
            }
        }

        /// <summary>
        /// Asynchronously returns an object to the pool with async validation support
        /// </summary>
        /// <param name="obj">The object to be returned</param>
        /// <exception cref="NoObjectsInPoolException">Raised if the object was not in the active objects list</exception>
        public virtual async ValueTask ReturnObjectAsync(PoolModel<T> obj)
        {
            ArgumentNullException.ThrowIfNull(obj);
            if (LifecycleState == PoolLifecycleState.Disposed) throw new ObjectDisposedException(GetType().Name);

            var unwrapped = obj.Unwrap();

            // Register this return operation before releasing the active lease so concurrent
            // ShutdownAsync / DisposeAsync cannot finalize while async hooks or disposal are still running.
            Interlocked.Increment(ref _pendingCleanupCount);
            var leaseReleased = false;
            var resourceHandled = false;

            try
            {
                // Atomically validate pool ownership and lease identity before accepting the return.
                // A rejected lease must NOT be marked returned so its true owning pool can still reclaim it.
                if (!TryReleaseActiveLease(obj, unwrapped))
                {
                    Logger?.LogWarning(PoolConstants.Messages.ObjectNotInActiveList);
                    throw new NoObjectsInPoolException(PoolConstants.Messages.ObjectNotInPool);
                }

                leaseReleased = true;
                ReleaseActiveSlotSafe();
                await OnObjectReturnedAsync(unwrapped).ConfigureAwait(false);

                // If the pool is draining or disposed, dispose the returned object instead of re-pooling it.
                if (LifecycleState != PoolLifecycleState.Running)
                {
                    resourceHandled = true;
                    OnObjectDiscarded(unwrapped);
                    await DisposeObjectAsync(unwrapped).ConfigureAwait(false);
                    UpdateStatisticsOnReturn();
                    return;
                }

                if (!await ValidateForReturnAsync(unwrapped).ConfigureAwait(false))
                {
                    Logger?.LogWarning(PoolConstants.Messages.ValidationFailed);
                    resourceHandled = true;
                    OnObjectValidationFailed(unwrapped);
                    OnObjectDiscarded(unwrapped);
                    await DisposeDiscardedAsync(unwrapped).ConfigureAwait(false);
                    SignalAvailability();
                    UpdateStatisticsOnReturn();
                    return;
                }

                OnBeforeRePool(unwrapped);

                // Atomically check capacity and re-pool
                if (!this.PoolingPolicy.TryAdd(unwrapped, Configuration.MaxPoolSize))
                {
                    Logger?.LogDebug(PoolConstants.Messages.PoolAtMaxSize);
                    resourceHandled = true;
                    OnObjectDiscarded(unwrapped);
                    await DisposeDiscardedAsync(unwrapped).ConfigureAwait(false);
                    SignalAvailability();
                    UpdateStatisticsOnReturn();
                    return;
                }

                resourceHandled = true;

                if (LifecycleState != PoolLifecycleState.Running)
                {
                    await DrainIdleObjectsAsync().ConfigureAwait(false);
                    UpdateStatisticsOnReturn();
                    return;
                }

                SignalAvailability();
                UpdateStatisticsOnReturn();

                Logger?.LogDebug(PoolConstants.Messages.ObjectReturnedToPoolActiveAvailable,
                    ActiveObjectCount, PoolingPolicy.Count);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (leaseReleased && !resourceHandled)
                {
                    resourceHandled = true;
                    Logger?.LogError(ex, "Error while asynchronously returning object to pool; discarding resource");
                    OnObjectDiscarded(unwrapped);
                    await DisposeDiscardedAsync(unwrapped).ConfigureAwait(false);
                    if (LifecycleState == PoolLifecycleState.Running)
                    {
                        SignalAvailability();
                    }
                    UpdateStatisticsOnReturn();
                }

                throw;
            }
            finally
            {
                if (leaseReleased)
                {
                    obj.MarkReturned();
                }

                if (Interlocked.Decrement(ref _pendingCleanupCount) == 0)
                {
                    TryFinalizeDrain();
                }
            }
        }

        /// <summary>
        /// Updates pool statistics after an object is retrieved
        /// </summary>
        protected void UpdateStatisticsOnRetrieve()
        {
            var activeCount = ActiveObjectCount;
            statistics.IncrementRetrieved();
            statistics.CurrentActiveObjects = activeCount;
            statistics.UpdatePeakIfHigher(activeCount);
            if (Configuration.EnableDetailedStatistics)
            {
                statistics.CurrentAvailableObjects = this.PoolingPolicy.Count;
            }
        }

        /// <summary>
        /// Updates pool statistics after an object is returned
        /// </summary>
        protected void UpdateStatisticsOnReturn()
        {
            statistics.IncrementReturned();
            statistics.CurrentActiveObjects = ActiveObjectCount;
            if (Configuration.EnableDetailedStatistics)
            {
                statistics.CurrentAvailableObjects = this.PoolingPolicy.Count;
            }
        }

        /// <summary>
        /// Gets the number of available objects in the pool
        /// </summary>
        public int AvailableObjectCount => PoolingPolicy.Count;

        /// <summary>
        /// Gets the current pool statistics
        /// </summary>
        public PoolStatistics Statistics
        {
            get
            {
                statistics.CurrentActiveObjects = ActiveObjectCount;
                statistics.CurrentAvailableObjects = this.PoolingPolicy.Count;
                return statistics;
            }
        }
        
        #region IPoolHealth Implementation

        /// <summary>
        /// Checks if the pool is healthy
        /// </summary>
        public bool IsHealthy
        {
            get
            {
                var utilizationPct = UtilizationPercentage;
                var hasAvailableObjects = PoolingPolicy.Count > 0;
                var notOverCapacity = ActiveObjectCount < Configuration.MaxActiveObjects;
                
                return hasAvailableObjects && notOverCapacity && utilizationPct < PoolConstants.Thresholds.CriticalUtilizationThreshold;
            }
        }

        /// <summary>
        /// Gets the utilization percentage of the pool
        /// </summary>
        public double UtilizationPercentage
        {
            get
            {
                var totalCapacity = Math.Min(Configuration.MaxActiveObjects, Configuration.MaxPoolSize);
                if (totalCapacity == int.MaxValue) return 0.0; // Unlimited capacity
                
                return (double)ActiveObjectCount / totalCapacity * 100.0;
            }
        }

        /// <summary>
        /// Gets health status with details
        /// </summary>
        public PoolHealthStatus GetHealthStatus()
        {
            var availableCount = PoolingPolicy.Count;
            var activeCount = ActiveObjectCount;
            var status = new PoolHealthStatus
            {
                UtilizationPercentage = UtilizationPercentage,
                LastChecked = DateTime.UtcNow,
                Diagnostics =
                {
                    [PoolConstants.Diagnostics.TotalRetrieved] = statistics.TotalObjectsRetrieved,
                    [PoolConstants.Diagnostics.TotalReturned] = statistics.TotalObjectsReturned,
                    [PoolConstants.Diagnostics.PeakActive] = statistics.PeakActiveObjects,
                    [PoolConstants.Diagnostics.PoolEmptyEvents] = statistics.PoolEmptyCount,
                    [PoolConstants.Diagnostics.CurrentActive] = activeCount,
                    [PoolConstants.Diagnostics.CurrentAvailable] = availableCount
                }
            };

            // Check for warning conditions
            if (availableCount == 0)
            {
                status.Warnings.Add(PoolConstants.Messages.NoAvailableObjects);
                status.WarningCount++;
            }

            if (status.UtilizationPercentage > PoolConstants.Thresholds.HighUtilizationThreshold)
            {
                status.Warnings.Add(string.Format(PoolConstants.Messages.HighUtilizationFormat, status.UtilizationPercentage));
                status.WarningCount++;
            }

            if (statistics.PoolEmptyCount > 0)
            {
                status.Warnings.Add(string.Format(PoolConstants.Messages.EmptyCountWarningFormat, statistics.PoolEmptyCount));
                status.WarningCount++;
            }

            status.IsHealthy = IsHealthy;
            status.HealthMessage = status.IsHealthy ? PoolConstants.Messages.PoolHealthy : 
                string.Format(PoolConstants.Messages.PoolWarningsFormat, status.WarningCount, string.Join(", ", status.Warnings));

            return status;
        }

        #endregion

        /// <summary>
        /// Captures the current resource-availability notification version prior to attempting an acquisition.
        /// </summary>
        /// <returns>The current resource-availability version token.</returns>
        protected long CaptureAvailabilityVersion() => _availabilitySignal.CaptureVersion();

        /// <summary>
        /// Captures the current slot-availability notification version prior to attempting an acquisition.
        /// </summary>
        /// <returns>The current slot-availability version token.</returns>
        protected long CaptureSlotAvailabilityVersion() => _slotAvailabilitySignal.CaptureVersion();

        /// <summary>
        /// Signals currently waiting asynchronous consumers that a pooled resource has become available.
        /// </summary>
        protected void SignalAvailability() => _availabilitySignal.Signal();

        /// <summary>
        /// Waits until resource availability changes past <paramref name="observedVersion"/>, the pool is disposed,
        /// or <paramref name="cancellationToken"/> is cancelled.
        /// </summary>
        /// <param name="observedVersion">The version captured via <see cref="CaptureAvailabilityVersion"/> before the failed retrieval attempt.</param>
        /// <param name="cancellationToken">Token used to cancel or time out the wait.</param>
        protected Task WaitForAvailabilityAsync(long observedVersion, CancellationToken cancellationToken) =>
            _availabilitySignal.WaitAsync(observedVersion, cancellationToken);

        /// <summary>
        /// Waits until a concurrency slot is released past <paramref name="observedSlotVersion"/>, the pool is disposed,
        /// or <paramref name="cancellationToken"/> is cancelled.
        /// </summary>
        /// <param name="observedSlotVersion">The version captured via <see cref="CaptureSlotAvailabilityVersion"/> before the failed slot acquisition.</param>
        /// <param name="cancellationToken">Token used to cancel or time out the wait.</param>
        protected Task WaitForSlotAvailabilityAsync(long observedSlotVersion, CancellationToken cancellationToken) =>
            _slotAvailabilitySignal.WaitAsync(observedSlotVersion, cancellationToken);

        /// <summary>
        /// Asynchronously get an object from the pool
        /// </summary>
        /// <param name="timeout">Maximum time to wait for an object</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>A poolmodel</returns>
        public virtual async Task<PoolModel<T>> GetObjectAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default)
        {
            if (Disposed) throw new ObjectDisposedException(GetType().Name);

            var effectiveTimeout = timeout == TimeSpan.Zero ? Configuration.DefaultTimeout : timeout;

            Logger?.LogDebug(PoolConstants.Messages.StartingAsyncObjectRetrievalWithTimeout, effectiveTimeout);

            cancellationToken.ThrowIfCancellationRequested();

            // Capture both versions before the fast-path attempt so a concurrent slot release or return cannot be missed.
            var observedSlotVersion = CaptureSlotAvailabilityVersion();
            var observedResourceVersion = CaptureAvailabilityVersion();
            var failureReason = TryAcquireForAsync(out var poolModel, out var failureException);
            if (failureReason == AcquireFailureReason.None)
            {
                Logger?.LogDebug(PoolConstants.Messages.AsyncRetrievalSuccess);
                return poolModel!;
            }

            ThrowIfTerminalAcquireFailure(failureReason, failureException);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(effectiveTimeout);

            while (true)
            {
                try
                {
                    if (failureReason == AcquireFailureReason.NoCapacity)
                    {
                        await WaitForSlotAvailabilityAsync(observedSlotVersion, timeoutCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await WaitForAvailabilityAsync(observedResourceVersion, timeoutCts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        Logger?.LogDebug(PoolConstants.Messages.AsyncRetrievalCancelled);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    // Inner timeout CTS fired.
                    Logger?.LogWarning(PoolConstants.Messages.TimeoutWaitingFormat, effectiveTimeout);
                    throw new TimeoutException(string.Format(PoolConstants.Messages.TimeoutWaitingFormat, effectiveTimeout));
                }

                if (Disposed) throw new ObjectDisposedException(GetType().Name);
                cancellationToken.ThrowIfCancellationRequested();

                observedSlotVersion = CaptureSlotAvailabilityVersion();
                observedResourceVersion = CaptureAvailabilityVersion();
                failureReason = TryAcquireForAsync(out poolModel, out failureException);
                if (failureReason == AcquireFailureReason.None)
                {
                    Logger?.LogDebug(PoolConstants.Messages.AsyncRetrievalSuccess);
                    return poolModel!;
                }

                ThrowIfTerminalAcquireFailure(failureReason, failureException);
                // Another thread consumed the slot or resource; wait on the matching availability signal.
            }
        }

        private void ThrowIfTerminalAcquireFailure(AcquireFailureReason reason, Exception? failureException)
        {
            if (reason == AcquireFailureReason.Disposed)
            {
                throw new ObjectDisposedException(GetType().Name);
            }

            if (reason is AcquireFailureReason.FactoryFailure or AcquireFailureReason.CircuitBreakerOpen)
            {
                if (failureException is not null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failureException).Throw();
                }

                throw new UnableToCreateObjectException(PoolConstants.Messages.CannotCreateObject);
            }
        }

        #region IPoolMetrics Implementation

        /// <summary>
        /// Export metrics with tags/labels for dimensional monitoring
        /// </summary>
        public virtual Dictionary<string, object> ExportMetrics(Dictionary<string, string>? tags = null)
        {
            var metrics = new Dictionary<string, object>
            {
                [PoolConstants.Metrics.RetrievedTotal] = statistics.TotalObjectsRetrieved,
                [PoolConstants.Metrics.ReturnedTotal] = statistics.TotalObjectsReturned,
                [PoolConstants.Metrics.ActiveCurrent] = ActiveObjectCount,
                [PoolConstants.Metrics.AvailableCurrent] = PoolingPolicy.Count,
                [PoolConstants.Metrics.ActivePeak] = statistics.PeakActiveObjects,
                [PoolConstants.Metrics.EmptyEventsTotal] = statistics.PoolEmptyCount,
                [PoolConstants.Metrics.UtilizationPercentage] = UtilizationPercentage,
                [PoolConstants.Metrics.HealthStatus] = IsHealthy ? 1 : 0,
                [PoolConstants.Metrics.MaxSize] = Configuration.MaxPoolSize == int.MaxValue ? -1 : Configuration.MaxPoolSize,
                [PoolConstants.Metrics.MaxActive] = Configuration.MaxActiveObjects == int.MaxValue ? -1 : Configuration.MaxActiveObjects,
                [PoolConstants.Metrics.StartTime] = statistics.StatisticsStartTime,
                [PoolConstants.Metrics.UptimeSeconds] = (DateTime.UtcNow - statistics.StatisticsStartTime).TotalSeconds
            };

            if (tags != null)
            {
                foreach (var tag in tags)
                {
                    metrics[$"{PoolConstants.Metrics.TagPrefix}{tag.Key}"] = tag.Value;
                }
            }

            return metrics;
        }

        /// <summary>
        /// Convenience method to export metrics in Prometheus exposition format directly from the pool.
        /// </summary>
        /// <param name="tags">Optional tags to include as labels.</param>
        /// <returns>Prometheus exposition formatted text.</returns>
        public string ExportMetricsPrometheus(Dictionary<string, string>? tags = null)
        {
            return PrometheusExporter.ExportMetricsPrometheus(this, tags);
        }

        /// <summary>
        /// Reset metrics counters (useful for testing or periodic resets)
        /// </summary>
        public void ResetMetrics()
        {
            Logger?.LogInformation(PoolConstants.Messages.ResettingMetrics);
            statistics.Reset(ActiveObjectCount, PoolingPolicy.Count);
        }

        #endregion

        #region IDisposable and IAsyncDisposable Implementation

        /// <summary>
        /// Generates a unique, non-zero lease identifier for a newly acquired <see cref="PoolModel{T}"/>.
        /// </summary>
        protected static long NextLeaseId()
        {
            long id;
            do
            {
                id = Interlocked.Increment(ref s_nextLeaseId);
            } while (id == 0);

            return id;
        }

        /// <summary>
        /// Creates a <see cref="PoolModel{T}"/> bound to this pool and the specified lease identifier.
        /// </summary>
        protected PoolModel<T> CreatePoolModel(T value, long leaseId) => new(value, this, leaseId);

        /// <summary>
        /// Registers an active object lease and increments <see cref="ActiveObjectCount"/> atomically.
        /// </summary>
        protected bool TryRegisterActiveLease(T item, long leaseId)
        {
            if (this.ActiveObjects.TryAdd(item, leaseId))
            {
                Interlocked.Increment(ref _activeCount);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Atomically removes the specified object and lease identifier from <see cref="ActiveObjects"/>
        /// and decrements <see cref="ActiveObjectCount"/> if removed.
        /// </summary>
        protected bool TryRemoveActiveLease(T item, long leaseId)
        {
            if (this.ActiveObjects.TryRemove(new KeyValuePair<T, long>(item, leaseId)))
            {
                Interlocked.Decrement(ref _activeCount);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Atomically validates that <paramref name="obj"/> belongs to this pool and matches the active lease
        /// for <paramref name="unwrapped"/>, removing it from <see cref="ActiveObjects"/> if valid.
        /// </summary>
        protected bool TryReleaseActiveLease(PoolModel<T> obj, T unwrapped)
        {
            if (!ReferenceEquals(obj.Pool, this) || obj.LeaseId == 0)
            {
                return false;
            }

            return TryRemoveActiveLease(unwrapped, obj.LeaseId);
        }

        /// <summary>
        /// Attempts to reserve an active object slot, returning false if capacity is exhausted or the pool is disposed.
        /// </summary>
        protected bool TryAcquireActiveSlot()
        {
            try
            {
                return this.ActiveObjectSlots.Wait(0);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        /// <summary>
        /// Releases an active object slot and notifies waiters blocked on concurrency capacity,
        /// ignoring disposal races during concurrent shutdown.
        /// </summary>
        protected void ReleaseActiveSlotSafe()
        {
            try
            {
                this.ActiveObjectSlots.Release();
                _slotAvailabilitySignal.Signal();
            }
            catch (ObjectDisposedException)
            {
                // Pool finalized concurrently during shutdown.
            }
        }

        /// <summary>
        /// Invoked exactly once when the pool transitions from <see cref="PoolLifecycleState.Running"/> to <see cref="PoolLifecycleState.Draining"/>.
        /// </summary>
        protected virtual void OnBeginDraining()
        {
        }

        /// <summary>
        /// Invoked exactly once when the pool transitions from <see cref="PoolLifecycleState.Draining"/> to <see cref="PoolLifecycleState.Disposed"/>.
        /// </summary>
        protected virtual void OnFinalizeDisposed()
        {
        }

        /// <summary>
        /// Transitions the pool from <see cref="PoolLifecycleState.Draining"/> to <see cref="PoolLifecycleState.Disposed"/>
        /// if no active objects and no in-flight cleanup operations remain.
        /// </summary>
        protected void TryFinalizeDrain()
        {
            if (LifecycleState == PoolLifecycleState.Draining
                && ActiveObjects.IsEmpty
                && Volatile.Read(ref _pendingCleanupCount) == 0)
            {
                FinalizeDisposal();
            }
        }

        /// <summary>
        /// Synchronously drains and disposes any idle objects currently stored in the pooling policy.
        /// </summary>
        protected void DrainIdleObjectsSync()
        {
            Interlocked.Increment(ref _pendingCleanupCount);
            try
            {
                while (PoolingPolicy.TryTake(out var obj))
                {
                    if (obj is not null)
                    {
                        DisposeObject(obj);
                    }
                }
            }
            finally
            {
                if (Interlocked.Decrement(ref _pendingCleanupCount) == 0)
                {
                    TryFinalizeDrain();
                }
            }
        }

        /// <summary>
        /// Asynchronously drains and disposes any idle objects currently stored in the pooling policy.
        /// </summary>
        protected async ValueTask DrainIdleObjectsAsync()
        {
            Interlocked.Increment(ref _pendingCleanupCount);
            try
            {
                while (PoolingPolicy.TryTake(out var obj))
                {
                    if (obj is not null)
                    {
                        await DisposeObjectAsync(obj).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                if (Interlocked.Decrement(ref _pendingCleanupCount) == 0)
                {
                    TryFinalizeDrain();
                }
            }
        }

        private bool TryEnterDrainingWithCleanupReservation()
        {
            // Reserve the initial drain operation BEFORE transitioning to Draining so no concurrent
            // return can observe (Draining && ActiveObjects.IsEmpty && _pendingCleanupCount == 0)
            // before the initial idle-object drain finishes.
            Interlocked.Increment(ref _pendingCleanupCount);
            if (Interlocked.CompareExchange(
                    ref _lifecycleState,
                    (int)PoolLifecycleState.Draining,
                    (int)PoolLifecycleState.Running) != (int)PoolLifecycleState.Running)
            {
                ReleaseCleanupReservation();
                return false;
            }

            OnBeginDraining();
            _availabilitySignal.Dispose();
            _slotAvailabilitySignal.Dispose();
            return true;
        }

        private void ReleaseCleanupReservation()
        {
            if (Interlocked.Decrement(ref _pendingCleanupCount) == 0)
            {
                TryFinalizeDrain();
            }
        }

        private void FinalizeDisposal()
        {
            if (Interlocked.CompareExchange(
                    ref _lifecycleState,
                    (int)PoolLifecycleState.Disposed,
                    (int)PoolLifecycleState.Draining) == (int)PoolLifecycleState.Draining)
            {
                try
                {
                    OnFinalizeDisposed();
                    ActiveObjectSlots.Dispose();
                }
                finally
                {
                    // Signal drain completion only AFTER internal components have been finalized.
                    _drainCompleted.TrySetResult(true);
                }
            }
        }

        private async ValueTask ForceDisposeRemainingActiveObjectsAsync()
        {
            foreach (var entry in ActiveObjects)
            {
                if (TryRemoveActiveLease(entry.Key, entry.Value))
                {
                    await DisposeObjectAsync(entry.Key).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Gracefully shuts down the pool by transitioning to <see cref="PoolLifecycleState.Draining"/>,
        /// rejecting new acquisitions, disposing idle objects, and waiting up to the specified grace period
        /// (<paramref name="timeout"/>) for outstanding active leases and in-flight return cleanup to complete
        /// before force-disposing any remaining active objects.
        /// </summary>
        /// <remarks>
        /// <paramref name="timeout"/> is a <b>grace period</b> applied to waiting for outstanding active leases
        /// and in-flight return cleanup after idle resources have been drained—it is not a hard deadline on
        /// the total shutdown duration. Slow asynchronous disposal of idle or force-disposed resources is
        /// allowed to run to completion rather than being arbitrarily aborted.
        /// <para>
        /// Pass <see cref="TimeSpan.Zero"/> to skip the grace period and immediately force-dispose remaining
        /// active objects after idle objects are drained, or <see cref="Timeout.InfiniteTimeSpan"/> to wait
        /// indefinitely until all active leases are returned (or <paramref name="cancellationToken"/> is cancelled).
        /// If <paramref name="cancellationToken"/> is cancelled while waiting, <see cref="OperationCanceledException"/>
        /// is thrown and the pool remains in <see cref="PoolLifecycleState.Draining"/> so in-flight resources are
        /// still disposed cleanly when returned.
        /// </para>
        /// </remarks>
        /// <param name="timeout">
        /// Grace period to wait for outstanding active leases and in-flight return cleanup after idle objects are drained.
        /// Must be non-negative or <see cref="Timeout.InfiniteTimeSpan"/>.
        /// </param>
        /// <param name="cancellationToken">Cancellation token to cancel waiting during the grace period.</param>
        public virtual async Task ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be non-negative or Timeout.InfiniteTimeSpan.");
            }

            if (LifecycleState == PoolLifecycleState.Disposed)
            {
                await _drainCompleted.Task.ConfigureAwait(false);
                return;
            }

            var enteredDraining = TryEnterDrainingWithCleanupReservation();
            try
            {
                if (enteredDraining)
                {
                    Logger?.LogInformation("Gracefully shutting down ObjectPool with {Active} active objects and {Available} available objects",
                        ActiveObjectCount, PoolingPolicy.Count);
                }

                await DrainIdleObjectsAsync().ConfigureAwait(false);
            }
            finally
            {
                if (enteredDraining)
                {
                    ReleaseCleanupReservation();
                }
            }

            TryFinalizeDrain();

            if (LifecycleState == PoolLifecycleState.Disposed)
            {
                await _drainCompleted.Task.ConfigureAwait(false);
                GC.SuppressFinalize(this);
                return;
            }

            if (timeout != TimeSpan.Zero)
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                if (timeout != Timeout.InfiniteTimeSpan)
                {
                    timeoutCts.CancelAfter(timeout);
                }

                try
                {
                    await _drainCompleted.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                    GC.SuppressFinalize(this);
                    return;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    Logger?.LogWarning(
                        "Graceful shutdown timed out after {Timeout} with {Active} active objects remaining; force-disposing remaining objects",
                        timeout, ActiveObjectCount);
                }
            }

            await ForceDisposeRemainingActiveObjectsAsync().ConfigureAwait(false);
            FinalizeDisposal();
            await _drainCompleted.Task.ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Asynchronously disposes the object pool. Idle objects are disposed immediately; any currently
        /// active objects remain usable until returned, at which point they are disposed and the pool
        /// transitions to <see cref="PoolLifecycleState.Disposed"/>.
        /// </summary>
        public virtual async ValueTask DisposeAsync()
        {
            if (LifecycleState == PoolLifecycleState.Disposed)
            {
                return;
            }

            var enteredDraining = TryEnterDrainingWithCleanupReservation();
            try
            {
                if (enteredDraining)
                {
                    Logger?.LogInformation("Asynchronously disposing ObjectPool with {Active} active objects and {Available} available objects",
                        ActiveObjectCount, PoolingPolicy.Count);
                }

                await DrainIdleObjectsAsync().ConfigureAwait(false);
            }
            finally
            {
                if (enteredDraining)
                {
                    ReleaseCleanupReservation();
                }
            }

            TryFinalizeDrain();
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Helper method to synchronously dispose an object if it implements IDisposable
        /// </summary>
        protected virtual void DisposeObject(T obj)
        {
            try
            {
                if (obj is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger?.LogWarning(ex, "Error disposing object of type {Type}", typeof(T).Name);
            }
        }

        /// <summary>
        /// Helper method to dispose an object, preferring async disposal if available
        /// </summary>
        protected virtual async ValueTask DisposeObjectAsync(T obj)
        {
            try
            {
                if (obj is IAsyncDisposable asyncDisposable)
                {
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                }
                else if (obj is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Logger?.LogWarning(ex, "Error disposing object of type {Type}", typeof(T).Name);
            }
        }

        /// <summary>
        /// Dispose the pool and clean up resources
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Protected dispose method
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            if (!disposing || LifecycleState == PoolLifecycleState.Disposed)
            {
                return;
            }

            var enteredDraining = TryEnterDrainingWithCleanupReservation();
            try
            {
                if (enteredDraining)
                {
                    Logger?.LogInformation("Disposing ObjectPool with {Active} active objects and {Available} available objects",
                        ActiveObjectCount, PoolingPolicy.Count);
                }

                DrainIdleObjectsSync();
            }
            finally
            {
                if (enteredDraining)
                {
                    ReleaseCleanupReservation();
                }
            }

            TryFinalizeDrain();
        }

        #endregion
    }
}
