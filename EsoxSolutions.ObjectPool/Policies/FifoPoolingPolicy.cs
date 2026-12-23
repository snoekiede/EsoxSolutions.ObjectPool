namespace EsoxSolutions.ObjectPool.Policies
{
    /// <summary>
    /// First-In-First-Out (FIFO) pooling policy backed by a circular buffer (ring buffer).
    /// Objects are retrieved in the order they were returned to the pool without per-insertion node allocations.
    /// Best for: Fair scheduling, round-robin distribution, aging prevention.
    /// </summary>
    /// <typeparam name="T">The type of object managed by the pool</typeparam>
    public class FifoPoolingPolicy<T> : IPoolingPolicy<T> where T : notnull
    {
        private T?[] _buffer = new T?[4];
        private int _head;
        private int _tail;
        private int _count;
        private readonly object _lock = new();

        /// <inheritdoc/>
        public string PolicyName => "FIFO";

        /// <inheritdoc/>
        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _count;
                }
            }
        }

        /// <inheritdoc/>
        public void Add(T item)
        {
            ArgumentNullException.ThrowIfNull(item);
            lock (_lock)
            {
                EnqueueLocked(item);
            }
        }

        /// <inheritdoc/>
        public bool TryAdd(T item, int maximumCapacity)
        {
            ArgumentNullException.ThrowIfNull(item);
            if (maximumCapacity <= 0)
            {
                return false;
            }

            lock (_lock)
            {
                if (_count >= maximumCapacity)
                {
                    return false;
                }

                EnqueueLocked(item);
                return true;
            }
        }

        /// <inheritdoc/>
        public bool TryTake(out T? item)
        {
            lock (_lock)
            {
                if (_count == 0)
                {
                    item = default;
                    return false;
                }

                item = _buffer[_head];
                _buffer[_head] = default;
                _head = (_head + 1) % _buffer.Length;
                _count--;
                return true;
            }
        }

        /// <inheritdoc/>
        public bool TryTake(Func<T, bool> predicate, out T? item)
        {
            ArgumentNullException.ThrowIfNull(predicate);

            lock (_lock)
            {
                for (int offset = 0; offset < _count; offset++)
                {
                    int index = (_head + offset) % _buffer.Length;
                    var candidate = _buffer[index]!;
                    if (predicate(candidate))
                    {
                        item = candidate;
                        RemoveAtOffsetLocked(offset);
                        return true;
                    }
                }

                item = default;
                return false;
            }
        }

        /// <inheritdoc/>
        public void Clear()
        {
            lock (_lock)
            {
                Array.Clear(_buffer, 0, _buffer.Length);
                _head = 0;
                _tail = 0;
                _count = 0;
            }
        }

        /// <inheritdoc/>
        public IEnumerable<T> GetAll()
        {
            lock (_lock)
            {
                var snapshot = new T[_count];
                for (int offset = 0; offset < _count; offset++)
                {
                    snapshot[offset] = _buffer[(_head + offset) % _buffer.Length]!;
                }

                return snapshot;
            }
        }

        private void EnqueueLocked(T item)
        {
            if (_count == _buffer.Length)
            {
                GrowLocked();
            }

            _buffer[_tail] = item;
            _tail = (_tail + 1) % _buffer.Length;
            _count++;
        }

        private void GrowLocked()
        {
            int newCapacity = _buffer.Length * 2;
            var newBuffer = new T?[newCapacity];
            for (int offset = 0; offset < _count; offset++)
            {
                newBuffer[offset] = _buffer[(_head + offset) % _buffer.Length];
            }

            _buffer = newBuffer;
            _head = 0;
            _tail = _count;
        }

        private void RemoveAtOffsetLocked(int offset)
        {
            int capacity = _buffer.Length;
            if (offset == 0)
            {
                _buffer[_head] = default;
                _head = (_head + 1) % capacity;
            }
            else
            {
                for (int i = offset; i < _count - 1; i++)
                {
                    int dst = (_head + i) % capacity;
                    int src = (_head + i + 1) % capacity;
                    _buffer[dst] = _buffer[src];
                }

                _tail = (_tail - 1 + capacity) % capacity;
                _buffer[_tail] = default;
            }

            _count--;
        }
    }
}
