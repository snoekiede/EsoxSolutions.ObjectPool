using EsoxSolutions.ObjectPool.Constants;
using EsoxSolutions.ObjectPool.Exceptions;
using EsoxSolutions.ObjectPool.Interfaces;
using EsoxSolutions.ObjectPool.Models;
using Microsoft.Extensions.Logging;

namespace EsoxSolutions.ObjectPool.Pools
{
    /// <summary>
    /// Queryable object pool that extends <see cref="ObjectPool{T}"/> with predicate-based object retrieval
    /// </summary>
    /// <typeparam name="T">The type of object to be stored in the object pool</typeparam>
    public class QueryableObjectPool<T> : ObjectPool<T>, IQueryableObjectPool<T> where T : notnull
    {
        /// <summary>
        /// The constructor for the queryable object pool
        /// </summary>
        /// <param name="initialObjects">the list of initial objects</param>
        public QueryableObjectPool(List<T> initialObjects) : this(initialObjects, new PoolConfiguration(), null)
        {
        }

        /// <summary>
        /// Constructor for the queryable object pool with configuration and logging
        /// </summary>
        /// <param name="initialObjects">The list of initialized objects</param>
        /// <param name="configuration">Pool configuration options</param>
        /// <param name="logger">Logger instance</param>
        public QueryableObjectPool(List<T> initialObjects, PoolConfiguration? configuration, ILogger<QueryableObjectPool<T>>? logger = null)
            : base(initialObjects, configuration, (ILogger?)logger)
        {
        }

        /// <summary>
        /// Get objects from the pool which match the query. If no objects are available, an exception is thrown.
        /// </summary>
        /// <param name="query">the query to be performed</param>
        /// <returns>an object from the pool</returns>
        /// <exception cref="NoObjectsInPoolException">Thrown when no objects could be found</exception>
        public PoolModel<T> GetObject(Func<T, bool> query)
        {
            ArgumentNullException.ThrowIfNull(query);
            if (Disposed) throw new ObjectDisposedException(nameof(QueryableObjectPool<>));

            Logger?.LogDebug(PoolConstants.Messages.AttemptingToGetObjectFromPoolUsingQueryAvailableCount, PoolingPolicy.Count);
            
            if (!TryAcquireActiveSlot())
            {
                if (Disposed) throw new ObjectDisposedException(nameof(QueryableObjectPool<>));
                Logger?.LogWarning(PoolConstants.Messages.MaxActiveLimitFormat, Configuration.MaxActiveObjects);
                throw new InvalidOperationException(string.Format(PoolConstants.Messages.MaxActiveLimitFormat, 
                    Configuration.MaxActiveObjects));
            }

            var succeeded = false;
            try
            {
                if (!this.PoolingPolicy.TryTake(query, out var foundObject) || foundObject is null)
                {
                    if (Disposed) throw new ObjectDisposedException(nameof(QueryableObjectPool<>));
                    statistics.IncrementPoolEmpty();
                    Logger?.LogWarning(PoolConstants.Messages.NoObjectsInPoolMatchingYourQuery);
                    throw new NoObjectsInPoolException(PoolConstants.Messages.NoObjectsInPoolMatchingYourQuery);
                }

                var leaseId = NextLeaseId();
                if (!TryRegisterActiveLease(foundObject, leaseId))
                {
                    this.PoolingPolicy.Add(foundObject);
                    throw new InvalidOperationException("The object could not be registered as active.");
                }

                if (LifecycleState != PoolLifecycleState.Running)
                {
                    if (TryRemoveActiveLease(foundObject, leaseId))
                    {
                        DisposeObject(foundObject);
                    }

                    TryFinalizeDrain();
                    throw new ObjectDisposedException(nameof(QueryableObjectPool<>));
                }

                OnObjectAcquired(foundObject);
                UpdateStatisticsOnRetrieve();
                succeeded = true;

                Logger?.LogDebug(PoolConstants.Messages.ObjectMatchingQueryRetrievedFromPoolActiveAvailable, 
                    ActiveObjectCount, PoolingPolicy.Count);

                return CreatePoolModel(foundObject, leaseId);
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
        /// Try to get an object from the pool that matches the query without throwing an exception
        /// </summary>
        /// <param name="query">The query to be performed</param>
        /// <param name="poolModel">The pool model if successful</param>
        /// <returns>True if a matching object was retrieved, false otherwise</returns>
        public bool TryGetObject(Func<T, bool> query, out PoolModel<T>? poolModel) =>
            TryAcquireForAsync(query, out poolModel) == AcquireFailureReason.None;

        private AcquireFailureReason TryAcquireForAsync(Func<T, bool> query, out PoolModel<T>? poolModel)
        {
            ArgumentNullException.ThrowIfNull(query);
            poolModel = null;

            if (Disposed)
            {
                return AcquireFailureReason.Disposed;
            }

            if (!TryAcquireActiveSlot())
            {
                Logger?.LogDebug(PoolConstants.Messages.CannotGetObjectActiveObjectsLimitMaxactiveReached, Configuration.MaxActiveObjects);
                return Disposed ? AcquireFailureReason.Disposed : AcquireFailureReason.NoCapacity;
            }

            var succeeded = false;
            try
            {
                if (!this.PoolingPolicy.TryTake(query, out var foundObject) || foundObject is null)
                {
                    Logger?.LogDebug(PoolConstants.Messages.NoMatchingObjectAvailableRaceConditionTakenByAnotherThread);
                    return Disposed ? AcquireFailureReason.Disposed : AcquireFailureReason.NoResource;
                }

                var leaseId = NextLeaseId();
                if (!TryRegisterActiveLease(foundObject, leaseId))
                {
                    this.PoolingPolicy.Add(foundObject);
                    return AcquireFailureReason.NoResource;
                }

                if (LifecycleState != PoolLifecycleState.Running)
                {
                    if (TryRemoveActiveLease(foundObject, leaseId))
                    {
                        DisposeObject(foundObject);
                    }

                    TryFinalizeDrain();
                    return AcquireFailureReason.Disposed;
                }

                OnObjectAcquired(foundObject);
                UpdateStatisticsOnRetrieve();

                poolModel = CreatePoolModel(foundObject, leaseId);
                succeeded = true;
                Logger?.LogDebug(PoolConstants.Messages.ObjectMatchingQueryRetrievedSuccessfullyActiveAvailable, 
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
        /// Asynchronously get an object from the pool that matches the query
        /// </summary>
        /// <param name="query">The query to be performed</param>
        /// <param name="timeout">Maximum time to wait for an object</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>A poolmodel</returns>
        public async Task<PoolModel<T>> GetObjectAsync(Func<T, bool> query, TimeSpan timeout = default, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(query);
            if (Disposed) throw new ObjectDisposedException(nameof(QueryableObjectPool<>));

            var effectiveTimeout = timeout == TimeSpan.Zero ? Configuration.DefaultTimeout : timeout;

            Logger?.LogDebug(PoolConstants.Messages.StartingAsyncObjectRetrievalWithQueryAndTimeout, effectiveTimeout);

            cancellationToken.ThrowIfCancellationRequested();

            var observedSlotVersion = CaptureSlotAvailabilityVersion();
            var observedResourceVersion = CaptureAvailabilityVersion();
            var failureReason = TryAcquireForAsync(query, out var poolModel);
            if (failureReason == AcquireFailureReason.None)
            {
                Logger?.LogDebug(PoolConstants.Messages.SuccessfullyRetrievedObjectWithQueryAsynchronously);
                return poolModel!;
            }

            if (failureReason == AcquireFailureReason.Disposed)
            {
                throw new ObjectDisposedException(nameof(QueryableObjectPool<>));
            }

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
                    Logger?.LogWarning(PoolConstants.Messages.TimeoutWaitingForObjectMatchingQueryFromPoolAfter, effectiveTimeout);
                    throw new TimeoutException(string.Format(PoolConstants.Messages.TimeoutWaitingFormat, effectiveTimeout));
                }

                if (Disposed) throw new ObjectDisposedException(nameof(QueryableObjectPool<>));
                cancellationToken.ThrowIfCancellationRequested();

                observedSlotVersion = CaptureSlotAvailabilityVersion();
                observedResourceVersion = CaptureAvailabilityVersion();
                failureReason = TryAcquireForAsync(query, out poolModel);
                if (failureReason == AcquireFailureReason.None)
                {
                    Logger?.LogDebug(PoolConstants.Messages.SuccessfullyRetrievedObjectWithQueryAsynchronously);
                    return poolModel!;
                }

                if (failureReason == AcquireFailureReason.Disposed)
                {
                    throw new ObjectDisposedException(nameof(QueryableObjectPool<>));
                }
            }
        }

        /// <inheritdoc/>
        public override Dictionary<string, object> ExportMetrics(Dictionary<string, string>? tags = null)
        {
            var metrics = base.ExportMetrics(tags);
            metrics["pool_type"] = "queryable";
            return metrics;
        }
    }
}

