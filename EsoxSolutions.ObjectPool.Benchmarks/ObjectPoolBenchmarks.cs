using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using EsoxSolutions.ObjectPool.Lifecycle;
using EsoxSolutions.ObjectPool.Models;
using EsoxSolutions.ObjectPool.Policies;
using EsoxSolutions.ObjectPool.Pools;
using MsObjectPool = Microsoft.Extensions.ObjectPool;

namespace EsoxSolutions.ObjectPool.Benchmarks;

public sealed class PoolBenchmarkConfig : ManualConfig
{
    public PoolBenchmarkConfig()
    {
        AddColumn(StatisticColumn.P95);
        AddColumn(new Percentile99Column());
    }
}

internal sealed class Percentile99Column : IColumn
{
    public string Id => nameof(Percentile99Column);
    public string ColumnName => "P99";
    public bool AlwaysShow => true;
    public ColumnCategory Category => ColumnCategory.Statistics;
    public int PriorityInCategory => 10;
    public bool IsNumeric => true;
    public UnitType UnitType => UnitType.Time;
    public string Legend => "99th percentile";

    public string GetValue(Summary summary, BenchmarkCase benchmarkCase) =>
        GetValue(summary, benchmarkCase, SummaryStyle.Default);

    public string GetValue(Summary summary, BenchmarkCase benchmarkCase, SummaryStyle style)
    {
        var stats = summary[benchmarkCase]?.ResultStatistics;
        if (stats is null)
        {
            return "NA";
        }

        return $"{stats.Percentiles.Percentile(99):F2} ns";
    }

    public bool IsDefault(Summary summary, BenchmarkCase benchmarkCase) => false;
    public bool IsAvailable(Summary summary) => true;
}

public sealed class PooledPayload
{
    public int Id { get; set; }
}

/// <summary>
/// Single-threaded acquire/return throughput, allocations, and P95/P99 latency
/// comparing EsoxSolutions.ObjectPool against Microsoft.Extensions.ObjectPool.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(PoolBenchmarkConfig))]
public class SingleThreadedPoolBenchmarks
{
    private MsObjectPool.DefaultObjectPool<PooledPayload> _msPool = null!;
    private ObjectPool<PooledPayload> _esoxLifoPool = null!;
    private ObjectPool<PooledPayload> _esoxFifoPool = null!;
    private DynamicObjectPool<PooledPayload> _esoxDynamicNoHooks = null!;
    private DynamicObjectPool<PooledPayload> _esoxDynamicWithHooks = null!;

    [GlobalSetup]
    public void Setup()
    {
        const int poolSize = 64;

        _msPool = new MsObjectPool.DefaultObjectPool<PooledPayload>(
            new MsObjectPool.DefaultPooledObjectPolicy<PooledPayload>(),
            poolSize);

        var lifoItems = Enumerable.Range(0, poolSize).Select(i => new PooledPayload { Id = i }).ToList();
        var fifoItems = Enumerable.Range(0, poolSize).Select(i => new PooledPayload { Id = i }).ToList();

        _esoxLifoPool = new ObjectPool<PooledPayload>(
            lifoItems,
            new PoolConfiguration { MaxPoolSize = poolSize, MaxActiveObjects = poolSize, PoolingPolicyType = PoolingPolicyType.Lifo });

        _esoxFifoPool = new ObjectPool<PooledPayload>(
            fifoItems,
            new PoolConfiguration { MaxPoolSize = poolSize, MaxActiveObjects = poolSize, PoolingPolicyType = PoolingPolicyType.Fifo });

        _esoxDynamicNoHooks = new DynamicObjectPool<PooledPayload>(
            () => new PooledPayload(),
            Enumerable.Range(0, poolSize).Select(i => new PooledPayload { Id = i }).ToList(),
            new PoolConfiguration { MaxPoolSize = poolSize, MaxActiveObjects = poolSize });

        var hooks = new LifecycleHooks<PooledPayload>
        {
            OnAcquire = static p => p.Id++,
            OnReturn = static p => p.Id--
        };

        _esoxDynamicWithHooks = new DynamicObjectPool<PooledPayload>(
            () => new PooledPayload(),
            Enumerable.Range(0, poolSize).Select(i => new PooledPayload { Id = i }).ToList(),
            new PoolConfiguration<PooledPayload>
            {
                MaxPoolSize = poolSize,
                MaxActiveObjects = poolSize,
                TypedLifecycleHooks = hooks
            });
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _esoxLifoPool.Dispose();
        _esoxFifoPool.Dispose();
        _esoxDynamicNoHooks.Dispose();
        _esoxDynamicWithHooks.Dispose();
    }

    [Benchmark(Baseline = true)]
    public int MicrosoftExtensionsObjectPool()
    {
        var item = _msPool.Get();
        var id = item.Id;
        _msPool.Return(item);
        return id;
    }

    [Benchmark]
    public int EsoxObjectPool_Lifo()
    {
        using var model = _esoxLifoPool.GetObject();
        return model.Unwrap().Id;
    }

    [Benchmark]
    public int EsoxObjectPool_Fifo()
    {
        using var model = _esoxFifoPool.GetObject();
        return model.Unwrap().Id;
    }

    [Benchmark]
    public int EsoxDynamicPool_NoHooks()
    {
        using var model = _esoxDynamicNoHooks.GetObject();
        return model.Unwrap().Id;
    }

    [Benchmark]
    public int EsoxDynamicPool_WithLifecycleHooks()
    {
        using var model = _esoxDynamicWithHooks.GetObject();
        return model.Unwrap().Id;
    }
}

/// <summary>
/// Multi-threaded throughput and contention benchmarks with 4, 16, and 64 concurrent consumers.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(PoolBenchmarkConfig))]
public class ConcurrentPoolBenchmarks
{
    private const int OperationsPerConsumer = 256;

    [Params(4, 16, 64)]
    public int Consumers { get; set; }

    private MsObjectPool.DefaultObjectPool<PooledPayload> _msPool = null!;
    private ObjectPool<PooledPayload> _esoxLifoPool = null!;
    private ObjectPool<PooledPayload> _esoxFifoPool = null!;
    private DynamicObjectPool<PooledPayload> _esoxDynamicWithHooks = null!;

    [GlobalSetup]
    public void Setup()
    {
        var capacity = Math.Max(64, Consumers);

        _msPool = new MsObjectPool.DefaultObjectPool<PooledPayload>(
            new MsObjectPool.DefaultPooledObjectPolicy<PooledPayload>(),
            capacity);

        _esoxLifoPool = new ObjectPool<PooledPayload>(
            Enumerable.Range(0, capacity).Select(i => new PooledPayload { Id = i }).ToList(),
            new PoolConfiguration { MaxPoolSize = capacity, MaxActiveObjects = capacity, PoolingPolicyType = PoolingPolicyType.Lifo });

        _esoxFifoPool = new ObjectPool<PooledPayload>(
            Enumerable.Range(0, capacity).Select(i => new PooledPayload { Id = i }).ToList(),
            new PoolConfiguration { MaxPoolSize = capacity, MaxActiveObjects = capacity, PoolingPolicyType = PoolingPolicyType.Fifo });

        _esoxDynamicWithHooks = new DynamicObjectPool<PooledPayload>(
            () => new PooledPayload(),
            Enumerable.Range(0, capacity).Select(i => new PooledPayload { Id = i }).ToList(),
            new PoolConfiguration<PooledPayload>
            {
                MaxPoolSize = capacity,
                MaxActiveObjects = capacity,
                TypedLifecycleHooks = new LifecycleHooks<PooledPayload>
                {
                    OnAcquire = static p => p.Id++,
                    OnReturn = static p => p.Id--
                }
            });
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _esoxLifoPool.Dispose();
        _esoxFifoPool.Dispose();
        _esoxDynamicWithHooks.Dispose();
    }

    [Benchmark(Baseline = true)]
    public void MicrosoftExtensionsObjectPool_Concurrent()
    {
        Parallel.For(0, Consumers, new ParallelOptions { MaxDegreeOfParallelism = Consumers }, _ =>
        {
            for (var i = 0; i < OperationsPerConsumer; i++)
            {
                var item = _msPool.Get();
                _msPool.Return(item);
            }
        });
    }

    [Benchmark]
    public void EsoxObjectPool_Lifo_Concurrent()
    {
        Parallel.For(0, Consumers, new ParallelOptions { MaxDegreeOfParallelism = Consumers }, _ =>
        {
            for (var i = 0; i < OperationsPerConsumer; i++)
            {
                using var model = _esoxLifoPool.GetObject();
            }
        });
    }

    [Benchmark]
    public void EsoxObjectPool_Fifo_Concurrent()
    {
        Parallel.For(0, Consumers, new ParallelOptions { MaxDegreeOfParallelism = Consumers }, _ =>
        {
            for (var i = 0; i < OperationsPerConsumer; i++)
            {
                using var model = _esoxFifoPool.GetObject();
            }
        });
    }

    [Benchmark]
    public void EsoxDynamicPool_WithHooks_Concurrent()
    {
        Parallel.For(0, Consumers, new ParallelOptions { MaxDegreeOfParallelism = Consumers }, _ =>
        {
            for (var i = 0; i < OperationsPerConsumer; i++)
            {
                using var model = _esoxDynamicWithHooks.GetObject();
            }
        });
    }
}

/// <summary>
/// Benchmarks measuring behavior under pool exhaustion and predicate-based retrieval.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(PoolBenchmarkConfig))]
public class ExhaustionAndQueryBenchmarks
{
    private ObjectPool<PooledPayload> _exhaustedPool = null!;
    private PoolModel<PooledPayload> _heldModel = null!;
    private ObjectPool<PooledPayload> _asyncContendedPool = null!;
    private QueryableObjectPool<PooledPayload> _queryablePool = null!;

    [GlobalSetup]
    public void Setup()
    {
        _exhaustedPool = new ObjectPool<PooledPayload>([new PooledPayload { Id = 1 }]);
        _heldModel = _exhaustedPool.GetObject();

        _asyncContendedPool = new ObjectPool<PooledPayload>([new PooledPayload { Id = 1 }]);

        _queryablePool = new QueryableObjectPool<PooledPayload>(
            Enumerable.Range(0, 64).Select(i => new PooledPayload { Id = i }).ToList());
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _heldModel.Dispose();
        _exhaustedPool.Dispose();
        _asyncContendedPool.Dispose();
        _queryablePool.Dispose();
    }

    [Benchmark]
    public bool TryGetObject_WhenExhausted()
    {
        return _exhaustedPool.TryGetObject(out _);
    }

    [Benchmark]
    public async Task<int> GetObjectAsync_ContendedWaitAndWakeup()
    {
        var held = _asyncContendedPool.GetObject();
        var waiter = _asyncContendedPool.GetObjectAsync(TimeSpan.FromSeconds(5));
        held.Dispose();
        using var acquired = await waiter;
        return acquired.Unwrap().Id;
    }

    [Benchmark]
    public int QueryablePool_PredicateLookup_64Items()
    {
        using var model = _queryablePool.GetObject(static p => p.Id == 32);
        return model.Unwrap().Id;
    }
}
