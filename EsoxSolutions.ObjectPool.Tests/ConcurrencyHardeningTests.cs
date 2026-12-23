using System.Collections.Concurrent;
using EsoxSolutions.ObjectPool.Eviction;
using EsoxSolutions.ObjectPool.Models;
using EsoxSolutions.ObjectPool.Pools;

namespace EsoxSolutions.ObjectPool.Tests;

public class ConcurrencyHardeningTests
{
    [Fact]
    public async Task DynamicPool_EnforcesMaxActiveObjectsUnderConcurrency()
    {
        var configuration = new PoolConfiguration { MaxActiveObjects = 1 };
        var pool = new DynamicObjectPool<TestResource>(() => new TestResource(), configuration);
        var successes = 0;
        var acquiredModels = new ConcurrentBag<PoolModel<TestResource>>();

        var tasks = Enumerable.Range(0, 32)
            .Select(_ => Task.Run(() =>
            {
                try
                {
                    var model = pool.GetObject();
                    acquiredModels.Add(model);
                    Interlocked.Increment(ref successes);
                }
                catch (InvalidOperationException)
                {
                }
            }))
            .ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(1, successes);
        Assert.Equal(1, pool.Statistics.PeakActiveObjects);
        Assert.Equal(1, pool.Statistics.CurrentActiveObjects);

        foreach (var model in acquiredModels)
        {
            model.Dispose();
        }

        Assert.Equal(0, pool.Statistics.CurrentActiveObjects);

        // Verify that returning the object released the active slot so subsequent acquisitions succeed
        using var reusable = pool.GetObject();
        Assert.NotNull(reusable.Unwrap());
    }

    [Fact]
    public void PoolTracksDistinctReferenceInstancesWithEqualValues()
    {
        var first = new EqualResource("same");
        var second = new EqualResource("same");
        var pool = new ObjectPool<EqualResource>([first, second], new PoolConfiguration { MaxActiveObjects = 2 });

        using var firstModel = pool.GetObject();
        using var secondModel = pool.GetObject();

        Assert.Equal(2, pool.Statistics.CurrentActiveObjects);
        Assert.NotSame(firstModel.Unwrap(), secondModel.Unwrap());
    }

    [Fact]
    public async Task PoolModelBecomesTerminalWhenReturnFails()
    {
        var pool = new ObjectPool<TestResource>([new TestResource()]);
        var model = pool.GetObject();
        await pool.ShutdownAsync(TimeSpan.Zero);

        Assert.Throws<ObjectDisposedException>(() => model.Dispose());
        Assert.Throws<ObjectDisposedException>(() => model.Unwrap());
        model.Dispose();
    }

    [Fact]
    public void EvictionMetadataUpdatesAreSafeUnderConcurrency()
    {
        var observedAccessCount = 0;
        var manager = new EvictionManager<TestResource>(new EvictionConfiguration
        {
            Policy = EvictionPolicy.IdleTimeout,
            IdleTimeout = TimeSpan.FromHours(1),
            CustomEvictionPredicate = (_, metadata) =>
            {
                observedAccessCount = metadata.AccessCount;
                return false;
            }
        });
        var resource = new TestResource();
        manager.TrackObject(resource);

        Parallel.For(0, 1000, _ =>
        {
            manager.RecordAccess(resource);
            manager.RecordReturn(resource);
        });

        Assert.False(manager.ShouldEvict(resource));
        Assert.Equal(1000, observedAccessCount);
    }

    [Fact]
    public async Task HistoricalSynchronousReturns_DoNotAccumulateStaleAvailabilitySignals()
    {
        using var pool = new ObjectPool<TestResource>([new TestResource()]);

        for (var i = 0; i < 10_000; i++)
        {
            using var model = pool.GetObject();
        }

        // Hold the sole object so the pool is empty.
        using var held = pool.GetObject();
        Assert.Equal(0, pool.Statistics.PoolEmptyCount);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            pool.GetObjectAsync(TimeSpan.FromMilliseconds(50)));

        // Only the single fast-path TryGetObject attempt should have observed an empty pool;
        // historical returns must not trigger spurious wakeups.
        Assert.Equal(1, pool.Statistics.PoolEmptyCount);
    }

    [Fact]
    public async Task HistoricalAsyncFastPathReturns_DoNotAccumulateStaleAvailabilitySignals()
    {
        using var pool = new ObjectPool<TestResource>([new TestResource()]);

        for (var i = 0; i < 5_000; i++)
        {
            using var model = await pool.GetObjectAsync();
        }

        using var held = pool.GetObject();
        Assert.Equal(0, pool.Statistics.PoolEmptyCount);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            pool.GetObjectAsync(TimeSpan.FromMilliseconds(50)));

        Assert.Equal(1, pool.Statistics.PoolEmptyCount);
    }

    [Fact]
    public async Task AsyncWaiter_WakesPromptlyOnNewReturnAfterHistoricalTraffic()
    {
        using var pool = new ObjectPool<TestResource>([new TestResource()]);

        for (var i = 0; i < 10_000; i++)
        {
            using var model = pool.GetObject();
        }

        var held = pool.GetObject();
        var waiterTask = pool.GetObjectAsync(TimeSpan.FromSeconds(5));

        await Task.Delay(25);
        Assert.False(waiterTask.IsCompleted);
        Assert.Equal(1, pool.Statistics.PoolEmptyCount);

        held.Dispose();

        using var acquired = await waiterTask;
        Assert.NotNull(acquired.Unwrap());
        Assert.Equal(1, pool.Statistics.PoolEmptyCount);
    }

    [Fact]
    public async Task QueryablePool_NonMatchingReturn_DoesNotSpinWaiter()
    {
        using var pool = new QueryableObjectPool<int>([1, 2]);
        var first = pool.GetObject(x => x == 1);
        var second = pool.GetObject(x => x == 2);

        var predicateEvaluations = 0;
        var waiterTask = pool.GetObjectAsync(x =>
        {
            Interlocked.Increment(ref predicateEvaluations);
            return x == 2;
        }, TimeSpan.FromSeconds(5));

        // Return the non-matching item and wait briefly to confirm the waiter does not spin.
        first.Dispose();
        await Task.Delay(40);
        Assert.False(waiterTask.IsCompleted);
        var evaluationsAfterNonMatch = Volatile.Read(ref predicateEvaluations);
        Assert.InRange(evaluationsAfterNonMatch, 1, 4);

        // Returning the matching item wakes the waiter immediately.
        second.Dispose();
        using var acquired = await waiterTask;
        Assert.Equal(2, acquired.Unwrap());
    }

    [Fact]
    public async Task QueryablePool_NonMatchingReturn_DoesNotBusyWaitUntilTimeout()
    {
        using var pool = new QueryableObjectPool<string>(["US", "Europe"]);
        var us = pool.GetObject(r => r == "US");
        using var europe = pool.GetObject(r => r == "Europe");

        var predicateEvaluations = 0;
        var waiterTask = pool.GetObjectAsync(r =>
        {
            Interlocked.Increment(ref predicateEvaluations);
            return r == "Europe";
        }, TimeSpan.FromMilliseconds(120));

        // Return a non-matching object once; waiter should inspect it once and sleep until timeout.
        us.Dispose();

        await Assert.ThrowsAsync<TimeoutException>(() => waiterTask);
        Assert.Equal(1, Volatile.Read(ref predicateEvaluations));
    }

    [Fact]
    public async Task QueryablePool_ConcurrentDistinctPredicates_WakeMatchingWaiterWithoutStarvingOthers()
    {
        using var pool = new QueryableObjectPool<string>(["US", "Europe"]);
        var us = pool.GetObject(r => r == "US");
        var europe = pool.GetObject(r => r == "Europe");

        var europeEvaluations = 0;
        var europeWaiter = pool.GetObjectAsync(r =>
        {
            Interlocked.Increment(ref europeEvaluations);
            return r == "Europe";
        }, TimeSpan.FromSeconds(5));

        var usWaiter = pool.GetObjectAsync(r => r == "US", TimeSpan.FromSeconds(5));

        await Task.Delay(20);

        // Returning "US" should satisfy the US waiter while the Europe waiter returns to sleep.
        us.Dispose();
        using var acquiredUs = await usWaiter;
        Assert.Equal("US", acquiredUs.Unwrap());

        await Task.Delay(30);
        Assert.False(europeWaiter.IsCompleted);
        Assert.InRange(Volatile.Read(ref europeEvaluations), 0, 2);

        // Returning "Europe" should wake and satisfy the Europe waiter.
        europe.Dispose();
        using var acquiredEurope = await europeWaiter;
        Assert.Equal("Europe", acquiredEurope.Unwrap());
    }

    [Fact]
    public async Task PoolDisposal_WakesWaitingAsyncConsumerWithObjectDisposedException()
    {
        var pool = new ObjectPool<TestResource>([new TestResource()]);
        _ = pool.GetObject();

        var waiterTask = pool.GetObjectAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(25);
        Assert.False(waiterTask.IsCompleted);

        pool.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiterTask);
    }

    [Fact]
    public void ThrowingPredicate_ShouldReleaseActiveSlot()
    {
        using var pool = new QueryableObjectPool<int>(
            [1, 2, 3],
            new PoolConfiguration { MaxActiveObjects = 1 });

        Assert.Throws<InvalidOperationException>(() =>
            pool.GetObject(_ => throw new InvalidOperationException("Predicate failed")));

        using var item = pool.GetObject(x => x == 2);
        Assert.Equal(2, item.Unwrap());
    }

    [Fact]
    public void ThrowingPredicate_TryGetObject_ShouldReleaseActiveSlot()
    {
        using var pool = new QueryableObjectPool<int>(
            [1, 2, 3],
            new PoolConfiguration { MaxActiveObjects = 1 });

        Assert.Throws<InvalidOperationException>(() =>
            pool.TryGetObject(_ => throw new InvalidOperationException("Predicate failed"), out _));

        Assert.True(pool.TryGetObject(x => x == 2, out var item));
        using (item)
        {
            Assert.NotNull(item);
            Assert.Equal(2, item!.Unwrap());
        }
    }

    [Fact]
    public void ThrowingPredicate_WithPriorityPolicy_PreservesPooledItemsAndReleasesActiveSlot()
    {
        using var pool = new QueryableObjectPool<int>(
            [1, 2, 3],
            new PoolConfiguration
            {
                MaxActiveObjects = 1,
                PoolingPolicyType = EsoxSolutions.ObjectPool.Policies.PoolingPolicyType.Priority,
                PrioritySelector = (Func<int, int>)(x => x)
            });

        Assert.Throws<InvalidOperationException>(() =>
            pool.GetObject(x => x == 2 ? throw new InvalidOperationException("Predicate failed") : false));

        Assert.Equal(3, pool.AvailableObjectCount);
        using var item = pool.GetObject(x => x == 2);
        Assert.Equal(2, item.Unwrap());
    }

    [Fact]
    public void Dispose_WithActiveObjects_EntersDrainingAndDisposesOnReturn()
    {
        var r1 = new TrackingDisposableResource();
        var r2 = new TrackingDisposableResource();
        var pool = new ObjectPool<TrackingDisposableResource>([r1, r2]);

        Assert.Equal(PoolLifecycleState.Running, pool.LifecycleState);

        var activeModel = pool.GetObject();
        var active = activeModel.Unwrap();
        var idle = ReferenceEquals(active, r1) ? r2 : r1;

        pool.Dispose();

        Assert.Equal(PoolLifecycleState.Draining, pool.LifecycleState);
        Assert.Equal(1, idle.DisposeCount);
        Assert.Equal(0, active.DisposeCount);

        // New acquisitions must be rejected while draining
        Assert.Throws<ObjectDisposedException>(() => pool.GetObject());
        Assert.False(pool.TryGetObject(out _));

        // Returning the active object must succeed without throwing and dispose it
        activeModel.Dispose();

        Assert.Equal(1, active.DisposeCount);
        Assert.Equal(PoolLifecycleState.Disposed, pool.LifecycleState);
    }

    [Fact]
    public async Task ShutdownAsync_WaitsForActiveObjectsToReturnGracefully()
    {
        var r1 = new TrackingDisposableResource();
        var r2 = new TrackingDisposableResource();
        var pool = new ObjectPool<TrackingDisposableResource>([r1, r2]);

        var activeModel = pool.GetObject();
        var active = activeModel.Unwrap();
        var idle = ReferenceEquals(active, r1) ? r2 : r1;

        var shutdownTask = pool.ShutdownAsync(TimeSpan.FromSeconds(5));

        await Task.Delay(25);
        Assert.False(shutdownTask.IsCompleted);
        Assert.Equal(PoolLifecycleState.Draining, pool.LifecycleState);
        Assert.Equal(1, idle.DisposeCount);
        Assert.Equal(0, active.DisposeCount);

        // Worker completes and returns its model
        activeModel.Dispose();

        await shutdownTask;
        Assert.Equal(1, active.DisposeCount);
        Assert.Equal(PoolLifecycleState.Disposed, pool.LifecycleState);
    }

    [Fact]
    public async Task ShutdownAsync_ForceDisposesRemainingActiveObjectsAfterTimeout()
    {
        var r1 = new TrackingDisposableResource();
        var pool = new ObjectPool<TrackingDisposableResource>([r1]);

        _ = pool.GetObject(); // intentionally not returned

        await pool.ShutdownAsync(TimeSpan.FromMilliseconds(30));

        Assert.Equal(PoolLifecycleState.Disposed, pool.LifecycleState);
        Assert.Equal(1, r1.DisposeCount);
    }

    [Fact]
    public async Task ShutdownAsync_CancellationLeavesPoolDrainingWithoutDisposingActiveObject()
    {
        var r1 = new TrackingDisposableResource();
        var pool = new ObjectPool<TrackingDisposableResource>([r1]);

        var activeModel = pool.GetObject();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pool.ShutdownAsync(TimeSpan.FromSeconds(5), cts.Token));

        Assert.Equal(PoolLifecycleState.Draining, pool.LifecycleState);
        Assert.Equal(0, r1.DisposeCount);

        // Returning the active object still disposes it and finalizes the pool
        activeModel.Dispose();
        Assert.Equal(1, r1.DisposeCount);
        Assert.Equal(PoolLifecycleState.Disposed, pool.LifecycleState);
    }

    [Fact]
    public async Task ConcurrentDisposeCalls_DisposeEachPooledObjectExactlyOnce()
    {
        var resources = Enumerable.Range(0, 20).Select(_ => new TrackingDisposableResource()).ToList();
        var pool = new ObjectPool<TrackingDisposableResource>(resources);

        var tasks = Enumerable.Range(0, 16)
            .Select(i => i % 2 == 0
                ? Task.Run(() => pool.Dispose())
                : Task.Run(async () => await pool.DisposeAsync()))
            .ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(PoolLifecycleState.Disposed, pool.LifecycleState);
        Assert.All(resources, r => Assert.Equal(1, r.DisposeCount));
    }

    [Fact]
    public async Task DynamicPool_DisposeWithActiveObject_DrainsAndDisposesOnReturn()
    {
        var pool = new DynamicObjectPool<TrackingDisposableResource>(() => new TrackingDisposableResource());
        var activeModel = pool.GetObject();
        var active = activeModel.Unwrap();

        await pool.DisposeAsync();

        Assert.Equal(PoolLifecycleState.Draining, pool.LifecycleState);
        Assert.Equal(0, active.DisposeCount);
        Assert.Throws<ObjectDisposedException>(() => pool.GetObject());

        await activeModel.DisposeAsync();

        Assert.Equal(1, active.DisposeCount);
        Assert.Equal(PoolLifecycleState.Disposed, pool.LifecycleState);
    }

    [Fact]
    public async Task DynamicPool_ConcurrentReturns_EnforceMaxPoolSizeAtomically()
    {
        const int maxPoolSize = 5;
        const int totalAcquired = 64;

        var created = new ConcurrentBag<TrackingDisposableResource>();
        using var pool = new DynamicObjectPool<TrackingDisposableResource>(
            () =>
            {
                var r = new TrackingDisposableResource();
                created.Add(r);
                return r;
            },
            new PoolConfiguration
            {
                MaxPoolSize = maxPoolSize,
                MaxActiveObjects = totalAcquired
            });

        var models = Enumerable.Range(0, totalAcquired).Select(_ => pool.GetObject()).ToArray();
        using var startGate = new ManualResetEventSlim(false);

        var returnTasks = models.Select(m => Task.Run(() =>
        {
            startGate.Wait();
            m.Dispose();
        })).ToArray();

        startGate.Set();
        await Task.WhenAll(returnTasks);

        Assert.Equal(maxPoolSize, pool.AvailableObjectCount);
        Assert.Equal(totalAcquired - maxPoolSize, created.Count(r => r.DisposeCount == 1));
        Assert.Equal(maxPoolSize, created.Count(r => r.DisposeCount == 0));
    }

    [Fact]
    public async Task DynamicPool_ConcurrentWarmUpAndReturns_NeverExceedMaxPoolSize()
    {
        const int maxPoolSize = 8;

        using var pool = new DynamicObjectPool<TrackingDisposableResource>(
            () => new TrackingDisposableResource(),
            new PoolConfiguration
            {
                MaxPoolSize = maxPoolSize,
                MaxActiveObjects = 32
            });

        var models = Enumerable.Range(0, 16).Select(_ => pool.GetObject()).ToArray();

        var warmupTask = pool.WarmUpAsync(maxPoolSize);
        var returnTasks = models.Select(m => Task.Run(() => m.Dispose())).ToArray();

        await Task.WhenAll(returnTasks.Append(warmupTask));

        Assert.InRange(pool.AvailableObjectCount, 0, maxPoolSize);
        Assert.Equal(maxPoolSize, pool.AvailableObjectCount);
    }

    [Theory]
    [InlineData(EsoxSolutions.ObjectPool.Policies.PoolingPolicyType.Fifo)]
    [InlineData(EsoxSolutions.ObjectPool.Policies.PoolingPolicyType.Lifo)]
    [InlineData(EsoxSolutions.ObjectPool.Policies.PoolingPolicyType.LeastRecentlyUsed)]
    [InlineData(EsoxSolutions.ObjectPool.Policies.PoolingPolicyType.Priority)]
    [InlineData(EsoxSolutions.ObjectPool.Policies.PoolingPolicyType.RoundRobin)]
    public async Task AllPoolingPolicies_TryAdd_EnforcesMaximumCapacityAtomically(
        EsoxSolutions.ObjectPool.Policies.PoolingPolicyType policyType)
    {
        const int maxCapacity = 10;
        const int writers = 64;

        var policy = EsoxSolutions.ObjectPool.Policies.PoolingPolicyFactory.Create<TestResource>(
            policyType,
            policyType == EsoxSolutions.ObjectPool.Policies.PoolingPolicyType.Priority ? _ => 1 : null);

        using var startGate = new ManualResetEventSlim(false);
        var addedCount = 0;

        var tasks = Enumerable.Range(0, writers).Select(_ => Task.Run(() =>
        {
            startGate.Wait();
            if (policy.TryAdd(new TestResource(), maxCapacity))
            {
                Interlocked.Increment(ref addedCount);
            }
        })).ToArray();

        startGate.Set();
        await Task.WhenAll(tasks);

        Assert.Equal(maxCapacity, addedCount);
        Assert.Equal(maxCapacity, policy.Count);
    }

    [Fact]
    public void ForgedPoolModel_CannotReturnActiveResourceOfOriginalLease()
    {
        using var pool = new ObjectPool<TestResource>([new TestResource()]);
        var original = pool.GetObject();

        var duplicate = new PoolModel<TestResource>(original.Unwrap(), pool);

        Assert.Throws<Exceptions.NoObjectsInPoolException>(() => duplicate.Dispose());

        // Original lease must remain intact and active
        Assert.Equal(0, pool.AvailableObjectCount);
        Assert.Equal(1, pool.Statistics.CurrentActiveObjects);
        Assert.NotNull(original.Unwrap());

        // Original consumer can still return the resource cleanly
        original.Dispose();
        Assert.Equal(1, pool.AvailableObjectCount);
        Assert.Equal(0, pool.Statistics.CurrentActiveObjects);
    }

    [Fact]
    public async Task ForgedPoolModel_CannotReturnActiveResourceAsyncInDynamicPool()
    {
        await using var pool = new DynamicObjectPool<TestResource>(() => new TestResource());
        var original = pool.GetObject();

        var duplicate = new PoolModel<TestResource>(original.Unwrap(), pool);

        await Assert.ThrowsAsync<Exceptions.NoObjectsInPoolException>(async () => await duplicate.DisposeAsync());

        Assert.Equal(0, pool.AvailableObjectCount);
        Assert.Equal(1, pool.Statistics.CurrentActiveObjects);

        await original.DisposeAsync();
        Assert.Equal(1, pool.AvailableObjectCount);
        Assert.Equal(0, pool.Statistics.CurrentActiveObjects);
    }

    [Fact]
    public void PoolModelFromDifferentPoolWithEqualValue_CannotReleaseActiveLease()
    {
        using var pool1 = new ObjectPool<int>([42]);
        using var pool2 = new ObjectPool<int>([42]);

        var model1 = pool1.GetObject();
        using var model2 = pool2.GetObject();

        Assert.Throws<Exceptions.NoObjectsInPoolException>(() => pool2.ReturnObject(model1));

        // pool2's active lease must not have been disturbed
        Assert.Equal(0, pool2.AvailableObjectCount);
        Assert.Equal(1, pool2.Statistics.CurrentActiveObjects);

        // model1 must still be usable and returnable to its owning pool (pool1)
        Assert.Equal(42, model1.Unwrap());
        model1.Dispose();
        Assert.Equal(1, pool1.AvailableObjectCount);
        Assert.Equal(0, pool1.Statistics.CurrentActiveObjects);
    }

    [Fact]
    public async Task PoolModelFromDifferentPool_AsyncReturnRejection_PreservesLeaseForOwningPool()
    {
        await using var pool1 = new ObjectPool<int>([42]);
        await using var pool2 = new ObjectPool<int>([42]);

        var model1 = pool1.GetObject();
        await using var model2 = pool2.GetObject();

        await Assert.ThrowsAsync<Exceptions.NoObjectsInPoolException>(
            async () => await pool2.ReturnObjectAsync(model1));

        // pool2's active lease must not have been disturbed
        Assert.Equal(0, pool2.AvailableObjectCount);
        Assert.Equal(1, pool2.Statistics.CurrentActiveObjects);

        // model1 must still be usable and returnable to its owning pool (pool1)
        Assert.Equal(42, model1.Unwrap());
        await model1.DisposeAsync();
        Assert.Equal(1, pool1.AvailableObjectCount);
        Assert.Equal(0, pool1.Statistics.CurrentActiveObjects);
    }

    [Fact]
    public async Task ShutdownAsync_WaitsForInFlightAsyncReturnHookAndDisposalToComplete()
    {
        var hookEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowHookToComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var config = new PoolConfiguration<TrackingDisposableResource>
        {
            TypedLifecycleHooks = new EsoxSolutions.ObjectPool.Lifecycle.LifecycleHooks<TrackingDisposableResource>
            {
                OnReturnAsync = async _ =>
                {
                    hookEntered.TrySetResult();
                    await allowHookToComplete.Task;
                }
            }
        };

        var pool = new DynamicObjectPool<TrackingDisposableResource>(() => new TrackingDisposableResource(), config);
        var model = pool.GetObject();
        var resource = model.Unwrap();

        // Start async return — lease is removed, then return suspends inside OnReturnAsync
        var returnTask = model.DisposeAsync().AsTask();
        await hookEntered.Task;

        // Initiate graceful shutdown while the async return hook is still suspended
        var shutdownTask = pool.ShutdownAsync(TimeSpan.FromSeconds(5));

        await Task.Delay(30);
        Assert.False(shutdownTask.IsCompleted);
        Assert.Equal(PoolLifecycleState.Draining, pool.LifecycleState);
        Assert.Equal(0, resource.DisposeCount);

        // Allow the return hook to finish; return will then dispose the resource and finalize shutdown
        allowHookToComplete.TrySetResult();

        await Task.WhenAll(returnTask, shutdownTask);

        Assert.Equal(PoolLifecycleState.Disposed, pool.LifecycleState);
        Assert.Equal(1, resource.DisposeCount);
    }

    [Fact]
    public async Task ShutdownAsync_WaitsForInFlightIdleResourceAsyncDisposalToComplete()
    {
        var disposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDisposeToComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var idleResource = new BlockingAsyncDisposableResource(disposeEntered, allowDisposeToComplete);
        var pool = new ObjectPool<BlockingAsyncDisposableResource>([idleResource]);

        // Start DisposeAsync, which dequeues the idle resource and suspends inside its DisposeAsync()
        var disposeTask = pool.DisposeAsync().AsTask();
        await disposeEntered.Task;

        // Concurrent ShutdownAsync must not complete while idle resource disposal is still running
        var shutdownTask = pool.ShutdownAsync(TimeSpan.FromSeconds(5));

        await Task.Delay(30);
        Assert.False(shutdownTask.IsCompleted);
        Assert.Equal(PoolLifecycleState.Draining, pool.LifecycleState);
        Assert.False(idleResource.IsDisposed);

        allowDisposeToComplete.TrySetResult();

        await Task.WhenAll(disposeTask, shutdownTask);

        Assert.True(idleResource.IsDisposed);
        Assert.Equal(PoolLifecycleState.Disposed, pool.LifecycleState);
    }

    [Fact]
    public async Task QueryablePool_SlowFailingPredicateReleasesSlot_WakesAsyncWaiterBlockedOnCapacity()
    {
        using var pool = new QueryableObjectPool<string>(
            ["Europe"],
            new PoolConfiguration { MaxActiveObjects = 1 });

        using var predicateStarted = new ManualResetEventSlim(false);
        using var allowPredicateToFinish = new ManualResetEventSlim(false);

        // Consumer A reserves the only active slot and evaluates a slow non-matching predicate
        var consumerATask = Task.Run(() =>
            pool.TryGetObject(item =>
            {
                predicateStarted.Set();
                allowPredicateToFinish.Wait();
                return item == "US";
            }, out _));

        Assert.True(predicateStarted.Wait(TimeSpan.FromSeconds(5)));

        // Consumer B requests an available resource while the sole slot is held
        var consumerBTask = pool.GetObjectAsync(item => item == "Europe", TimeSpan.FromSeconds(5));

        await Task.Delay(25);
        Assert.False(consumerBTask.IsCompleted);

        // Consumer A finishes with no match and releases the slot; Consumer B must wake promptly
        allowPredicateToFinish.Set();

        Assert.False(await consumerATask);
        using var acquired = await consumerBTask;
        Assert.Equal("Europe", acquired.Unwrap());
    }

    [Fact]
    public async Task QueryablePool_SlotReleaseFromFailedPredicate_DoesNotWakeResourceWaiter()
    {
        using var pool = new QueryableObjectPool<string>(
            ["US"],
            new PoolConfiguration { MaxActiveObjects = 2 });

        var predicateEvaluations = 0;
        var resourceWaiter = pool.GetObjectAsync(item =>
        {
            Interlocked.Increment(ref predicateEvaluations);
            return item == "Europe";
        }, TimeSpan.FromMilliseconds(120));

        await Task.Delay(20);

        // Repeatedly reserve and release slots via failing predicates without returning any resource
        for (var i = 0; i < 10; i++)
        {
            Assert.False(pool.TryGetObject(item => item == "Asia", out _));
        }

        await Assert.ThrowsAsync<TimeoutException>(() => resourceWaiter);

        // Resource waiter must only have evaluated its predicate on the initial attempt, not on slot releases
        Assert.Equal(1, Volatile.Read(ref predicateEvaluations));
    }

    [Fact]
    public async Task ShutdownAsync_DoesNotCompleteBeforeOnFinalizeDisposedFinishes()
    {
        var finalizeEntered = new ManualResetEventSlim(false);
        var allowFinalizeToComplete = new ManualResetEventSlim(false);
        var finalizeCompleted = false;

        var pool = new FinalizeTrackingPool<TrackingDisposableResource>(
            [new TrackingDisposableResource()],
            () =>
            {
                finalizeEntered.Set();
                allowFinalizeToComplete.Wait();
                Volatile.Write(ref finalizeCompleted, true);
            });

        var model = pool.GetObject();
        var shutdownTask = pool.ShutdownAsync(TimeSpan.FromSeconds(5));

        await Task.Delay(20);
        Assert.False(shutdownTask.IsCompleted);

        // Return the last active object on a background thread so FinalizeDisposal pauses inside OnFinalizeDisposed
        var returnTask = Task.Run(() => model.Dispose());
        Assert.True(finalizeEntered.Wait(TimeSpan.FromSeconds(5)));

        // ShutdownAsync must NOT complete while OnFinalizeDisposed is still running
        await Task.Delay(30);
        Assert.False(shutdownTask.IsCompleted);

        allowFinalizeToComplete.Set();
        await Task.WhenAll(returnTask, shutdownTask);

        Assert.True(Volatile.Read(ref finalizeCompleted));
        Assert.Equal(PoolLifecycleState.Disposed, pool.LifecycleState);
    }

    [Fact]
    public async Task DynamicPool_GetObjectAsync_PropagatesFactoryFailureImmediatelyAndRecoversOnRetry()
    {
        var attempts = 0;
        await using var pool = new DynamicObjectPool<TestResource>(() =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("Temporary factory failure");
            }

            return new TestResource();
        });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<Exceptions.UnableToCreateObjectException>(
            () => pool.GetObjectAsync(TimeSpan.FromSeconds(10)));
        sw.Stop();

        Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected fast failure, took {sw.Elapsed}.");

        // Subsequent call succeeds once the factory recovers
        await using var recovered = await pool.GetObjectAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(recovered.Unwrap());
    }

    [Fact]
    public void DynamicPool_TryGetObject_RemainsNonThrowingOnFactoryFailure()
    {
        using var pool = new DynamicObjectPool<TestResource>(() =>
            throw new InvalidOperationException("Factory failed"));

        Assert.False(pool.TryGetObject(out var model));
        Assert.Null(model);
    }

    [Fact]
    public async Task DynamicPool_GetObjectAsync_PropagatesCircuitBreakerOpenImmediately()
    {
        var config = new PoolConfiguration
        {
            CircuitBreakerConfiguration = new EsoxSolutions.ObjectPool.CircuitBreaker.CircuitBreakerConfiguration
            {
                FailureThreshold = 1,
                OpenDuration = TimeSpan.FromSeconds(30)
            }
        };

        await using var pool = new DynamicObjectPool<TestResource>(() => new TestResource(), config);
        pool.TripCircuitBreaker();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<EsoxSolutions.ObjectPool.CircuitBreaker.CircuitBreakerOpenException>(
            () => pool.GetObjectAsync(TimeSpan.FromSeconds(10)));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected fast failure, took {sw.Elapsed}.");
    }

    [Fact]
    public void ReturnObject_ThrowingPrioritySelector_DisposesResourceExactlyOnce()
    {
        var shouldThrow = false;
        var resource = new TrackingDisposableResource();
        var config = new PoolConfiguration<TrackingDisposableResource>
        {
            PoolingPolicyType = EsoxSolutions.ObjectPool.Policies.PoolingPolicyType.Priority,
            TypedPrioritySelector = _ => shouldThrow
                ? throw new InvalidOperationException("Priority selector failed on return")
                : 1
        };

        using var pool = new ObjectPool<TrackingDisposableResource>([resource], config);
        var model = pool.GetObject();

        shouldThrow = true;
        Assert.Throws<InvalidOperationException>(() => model.Dispose());

        Assert.Equal(1, resource.DisposeCount);
        Assert.Equal(0, pool.AvailableObjectCount);
        Assert.Equal(0, pool.Statistics.CurrentActiveObjects);
    }

    [Fact]
    public async Task ReturnObjectAsync_ThrowingPrioritySelector_DisposesResourceExactlyOnce()
    {
        var shouldThrow = false;
        var resource = new TrackingDisposableResource();
        var config = new PoolConfiguration<TrackingDisposableResource>
        {
            PoolingPolicyType = EsoxSolutions.ObjectPool.Policies.PoolingPolicyType.Priority,
            TypedPrioritySelector = _ => shouldThrow
                ? throw new InvalidOperationException("Priority selector failed on async return")
                : 1
        };

        await using var pool = new ObjectPool<TrackingDisposableResource>([resource], config);
        var model = pool.GetObject();

        shouldThrow = true;
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await model.DisposeAsync());

        Assert.Equal(1, resource.DisposeCount);
        Assert.Equal(0, pool.AvailableObjectCount);
        Assert.Equal(0, pool.Statistics.CurrentActiveObjects);
    }

    [Fact]
    public void ReturnObject_ThrowingPrioritySelector_PoolRemainsUsable()
    {
        var failingResource = new TrackingDisposableResource();
        var healthyResource = new TrackingDisposableResource();
        var failOnReturn = false;

        var config = new PoolConfiguration<TrackingDisposableResource>
        {
            MaxActiveObjects = 1,
            PoolingPolicyType = EsoxSolutions.ObjectPool.Policies.PoolingPolicyType.Priority,
            TypedPrioritySelector = r =>
            {
                if (failOnReturn && ReferenceEquals(r, failingResource))
                {
                    throw new InvalidOperationException("Priority selector failed");
                }

                return ReferenceEquals(r, failingResource) ? 10 : 1;
            }
        };

        using var pool = new ObjectPool<TrackingDisposableResource>([failingResource, healthyResource], config);

        // Acquire the higher-priority resource, then trigger selector failure on return
        var model1 = pool.GetObject();
        Assert.Same(failingResource, model1.Unwrap());

        failOnReturn = true;
        Assert.Throws<InvalidOperationException>(() => model1.Dispose());

        Assert.Equal(1, failingResource.DisposeCount);
        Assert.Equal(0, healthyResource.DisposeCount);

        // Concurrency slot was released and the pool remains usable for the remaining healthy resource
        using var model2 = pool.GetObject();
        Assert.Same(healthyResource, model2.Unwrap());
    }

    private sealed class FinalizeTrackingPool<T>(List<T> initialObjects, Action onFinalize)
        : ObjectPool<T>(initialObjects) where T : notnull
    {
        protected override void OnFinalizeDisposed()
        {
            onFinalize();
            base.OnFinalizeDisposed();
        }
    }

    private sealed class BlockingAsyncDisposableResource(
        TaskCompletionSource entered,
        TaskCompletionSource release) : IAsyncDisposable
    {
        public bool IsDisposed { get; private set; }

        public async ValueTask DisposeAsync()
        {
            entered.TrySetResult();
            await release.Task;
            IsDisposed = true;
        }
    }

    private sealed class TrackingDisposableResource : IDisposable, IAsyncDisposable
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Dispose() => Interlocked.Increment(ref _disposeCount);

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestResource
    {
    }

    private sealed class EqualResource(string id)
    {
        public string Id { get; } = id;

        public override bool Equals(object? obj) => obj is EqualResource other && Id == other.Id;
        public override int GetHashCode() => Id.GetHashCode(StringComparison.Ordinal);
    }
}
