using Xunit;
using App_API.Services;

namespace App_API.Tests
{
    public class BatchCountEventsByPartitionKeyAsyncTests
    {
        [Fact]
        public void BatchCountEventsByPartitionKeyAsync_MethodExists()
        {
            var method = typeof(TableStorageBatchService).GetMethod("BatchCountEventsByPartitionKeyAsync");
            Assert.NotNull(method);
        }
    }
}
