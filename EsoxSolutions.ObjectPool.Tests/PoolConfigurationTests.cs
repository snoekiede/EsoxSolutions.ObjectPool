using EsoxSolutions.ObjectPool.Models;
using EsoxSolutions.ObjectPool.Pools;

namespace EsoxSolutions.ObjectPool.Tests
{
    public class PoolConfigurationTests
    {
        [Fact]
        public void TestMaxPoolSizeLimit()
        {
            // Arrange
            var config = new PoolConfiguration
            {
                MaxPoolSize = 3 // Limit pool size to 3
            };
            
            var initialObjects = new List<int> { 1, 2, 3 };
            var pool = new ObjectPool<int>(initialObjects, config);
            
            // Act - Create and return more objects than the pool size
            using (pool.GetObject())
            using (pool.GetObject())
            {
                // Remove 2 objects, leaving 1 in pool
            }
            
            // Add more than max pool size
            var obj3 = pool.GetObject();
            var obj4 = pool.GetObject();
            var obj5 = pool.GetObject();
            
            // Return them all
            obj3.Dispose();
            obj4.Dispose();
            obj5.Dispose();
            
            // Assert - Pool should be limited to MaxPoolSize
            Assert.Equal(3, pool.AvailableObjectCount);
        }

        [Fact]
        public void TestMaxActiveObjectsLimit()
        {
            // Arrange
            var config = new PoolConfiguration
            {
                MaxActiveObjects = 2 // Limit to 2 active objects
            };
            
            var initialObjects = new List<int> { 1, 2, 3 };
            var pool = new ObjectPool<int>(initialObjects, config);
            
            // Act
            var obj1 = pool.GetObject();
            var obj2 = pool.GetObject();
            
            // Assert - Getting a third should throw
            Assert.Throws<InvalidOperationException>(pool.GetObject);
            
            // Clean up
            obj1.Dispose();
            obj2.Dispose();
        }

        [Fact]
        public void TestValidationFunction()
        {
            // Arrange
            var config = new PoolConfiguration
            {
                ValidateOnReturn = true,
                ValidationFunction = obj => (int)obj > 5 // Only values > 5 are valid
            };
            
            var initialObjects = new List<int> { 10, 3 };
            var pool = new ObjectPool<int>(initialObjects, config);
            
            // Act - Get both objects and return them
            var obj1 = pool.GetObject();
            var obj2 = pool.GetObject();
            
            obj1.Dispose(); // 10 should pass validation
            obj2.Dispose(); // 3 should fail validation
            
            // Assert - Only valid object should be in the pool
            Assert.Equal(1, pool.AvailableObjectCount);
        }

        [Fact]
        public void TestEmptyInitialObjectsList()
        {
            // Arrange & Act
            var pool = new ObjectPool<int>([]);
            
            // Assert
            Assert.Equal(0, pool.AvailableObjectCount);
        }

        [Fact]
        public void MutatingConfigurationAfterConstruction_DoesNotAffectRunningPool()
        {
            var config = new PoolConfiguration
            {
                MaxPoolSize = 2,
                MaxActiveObjects = 1,
                ValidateOnReturn = true,
                ValidationFunction = obj => (int)obj > 0
            };

            using var pool = new ObjectPool<int>([1, 2], config);

            // Mutate the caller's configuration instance after pool construction
            config.MaxActiveObjects = 100;
            config.MaxPoolSize = 100;
            config.ValidateOnReturn = false;
            config.ValidationFunction = null;

            // Reported metrics and actual concurrency limit must still reflect the original snapshot
            var metrics = pool.ExportMetrics();
            Assert.Equal(1, metrics[Constants.PoolConstants.Metrics.MaxActive]);
            Assert.Equal(2, metrics[Constants.PoolConstants.Metrics.MaxSize]);

            using var first = pool.GetObject();
            Assert.Throws<InvalidOperationException>(() => pool.GetObject());
            Assert.Equal(100.0, pool.UtilizationPercentage);
        }

        [Fact]
        public void TypedConfigurationSnapshot_IsIsolatedFromPostConstructionMutation()
        {
            var config = new PoolConfiguration<int>
            {
                MaxPoolSize = 2,
                ValidateOnReturn = true,
                TypedValidationFunction = x => x > 5
            };

            using var pool = new ObjectPool<int>([10, 2], config);

            // Mutate after construction
            config.ValidateOnReturn = false;
            config.TypedValidationFunction = _ => true;

            var first = pool.GetObject();
            var second = pool.GetObject();
            first.Dispose();
            second.Dispose();

            // Original validator (x > 5) must still have been enforced: only 10 remains pooled
            Assert.Equal(1, pool.AvailableObjectCount);
        }

        [Theory]
        [InlineData(0, 1)]
        [InlineData(-1, 1)]
        [InlineData(1, 0)]
        [InlineData(1, -5)]
        public void InvalidCapacityConfiguration_ThrowsArgumentOutOfRangeException(int maxPoolSize, int maxActive)
        {
            var config = new PoolConfiguration
            {
                MaxPoolSize = maxPoolSize,
                MaxActiveObjects = maxActive
            };

            Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectPool<int>([], config));
        }

        [Fact]
        public void InvalidDefaultTimeout_ThrowsArgumentOutOfRangeException()
        {
            var config = new PoolConfiguration
            {
                DefaultTimeout = TimeSpan.Zero
            };

            Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectPool<int>([], config));
        }
    }
}