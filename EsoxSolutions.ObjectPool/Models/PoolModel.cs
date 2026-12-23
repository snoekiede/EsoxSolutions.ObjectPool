using EsoxSolutions.ObjectPool.Interfaces;

namespace EsoxSolutions.ObjectPool.Models
{
    /// <summary>
    /// A wrapper for the object pool
    /// </summary>
    /// <typeparam name="T">The type of the object to be wrapped</typeparam>
    public sealed class PoolModel<T> : IDisposable, IAsyncDisposable
    {
        private readonly T _value;
        private readonly IObjectPool<T> _pool;
        // Two separate flags so that the disposed-check in Unwrap() only fires
        // after the object has been successfully returned to the pool.
        // _returnGuard: 0 = not yet returned, 1 = return in progress/done (CAS gate)
        // _disposed:    0 = usable, 1 = no longer usable (written after ReturnObject returns)
        private int _returnGuard;
        private int _disposed;

        /// <summary>
        /// Gets the unique lease identifier issued by the owning pool, or 0 for externally constructed wrappers.
        /// </summary>
        internal long LeaseId { get; }

        /// <summary>
        /// Gets the pool instance associated with this wrapper.
        /// </summary>
        internal IObjectPool<T> Pool => _pool;

        /// <summary>
        /// Constructor for the pool model
        /// </summary>
        /// <param name="value">The value to be wrapped</param>
        /// <param name="pool">The object pool to which this PoolModel belongs</param>
        public PoolModel(T value, IObjectPool<T> pool)
            : this(value, pool, leaseId: 0)
        {
        }

        /// <summary>
        /// Internal constructor for pool-issued leases carrying a unique lease identifier.
        /// </summary>
        internal PoolModel(T value, IObjectPool<T> pool, long leaseId)
        {
            ArgumentNullException.ThrowIfNull(value);
            ArgumentNullException.ThrowIfNull(pool);
            
            this._value = value;
            this._pool = pool;
            this.LeaseId = leaseId;
        }

        /// <summary>
        /// Unwraps the value
        /// </summary>
        /// <returns>The value</returns>
        /// <exception cref="ObjectDisposedException">Thrown when trying to access a disposed object</exception>
        public T Unwrap()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
            return this._value;
        }

        /// <summary>
        /// Marks this wrapper as returned and disposed so subsequent Unwrap() throws and Dispose() is a no-op.
        /// </summary>
        internal void MarkReturned()
        {
            Interlocked.Exchange(ref _returnGuard, 1);
            Volatile.Write(ref _disposed, 1);
        }

        /// <summary>
        /// Returns the poolmodel to the pool. Thread-safe: exactly one caller will perform the return.
        /// </summary>
        public void Dispose()
        {
            // Only the thread that flips _returnGuard from 0→1 performs the actual return.
            // _disposed is set to 1 afterwards so that Unwrap() prevents further use.
            if (Interlocked.CompareExchange(ref _returnGuard, 1, 0) == 0)
            {
                try
                {
                    this._pool.ReturnObject(this); // Unwrap() is safe here: _disposed is still 0
                }
                finally
                {
                    // A failed return is terminal for this wrapper; retrying could duplicate ownership.
                    Volatile.Write(ref _disposed, 1);
                }
            }
        }

        /// <summary>
        /// Asynchronously returns the poolmodel to the pool. Thread-safe: exactly one caller will perform the return.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.CompareExchange(ref _returnGuard, 1, 0) == 0)
            {
                try
                {
                    await this._pool.ReturnObjectAsync(this).ConfigureAwait(false);
                }
                finally
                {
                    Volatile.Write(ref _disposed, 1);
                }
            }
        }
    }
}
