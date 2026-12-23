namespace EsoxSolutions.ObjectPool.Models
{
    /// <summary>
    /// Represents the lifecycle state of an object pool.
    /// </summary>
    public enum PoolLifecycleState
    {
        /// <summary>
        /// The pool is active and accepts both acquisitions and returns.
        /// </summary>
        Running = 0,

        /// <summary>
        /// The pool is shutting down: new acquisitions are rejected while in-flight
        /// active objects remain usable and are disposed as they are returned.
        /// </summary>
        Draining = 1,

        /// <summary>
        /// All pool resources have been released.
        /// </summary>
        Disposed = 2
    }
}
