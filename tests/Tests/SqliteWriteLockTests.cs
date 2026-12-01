using TgJobAdAnalytics.Data;

namespace Tests;

public class SqliteWriteLockTests
{
    [Fact]
    public async Task CancelledWaiterDoesNotLeakWriterSlot()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var lease = await SqliteWriteLock.Acquire(deadline.Token);
        using (lease)
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var waiting = SqliteWriteLock.Acquire(cancellation.Token);
            Assert.False(waiting.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }

        lease.Dispose();
        using var next = await SqliteWriteLock.Acquire(deadline.Token);
    }
}
