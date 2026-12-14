using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Worker.Tests;

public sealed class PlayerUpdateQueueTests
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Burst_and_tier_upgrades_leave_no_wakeups_after_drain()
    {
        var queue = new PlayerUpdateQueue();
        foreach (var id in new[] { 1, 2, 3, 5, 6 }) queue.EnqueueBack(id);
        queue.EnqueueMissingPriority(3);
        queue.EnqueueMissingPriority(5);
        queue.EnqueueMissingPriority(5);
        queue.EnqueueFront(2);
        queue.EnqueueFront(4);
        queue.EnqueueBack(2);

        foreach (var expected in new[] { 4, 2, 3, 5, 1, 6 })
        {
            Assert.True(queue.TryDequeue(out var id));
            Assert.Equal(expected, id);
        }
        Assert.False(queue.TryDequeue(out _));

        var waiting = queue.WaitForItemAsync(IdleTimeout, default);
        Assert.False(waiting.IsCompleted);
        queue.EnqueueBack(1);
        await waiting.WaitAsync(TestTimeout);
        Assert.True(queue.TryDequeue(out var next));
        Assert.Equal(1, next);
    }

    [Fact]
    public async Task Arrival_between_empty_check_and_wait_stays_ready_until_last_dequeue()
    {
        var queue = new PlayerUpdateQueue();
        Assert.False(queue.TryDequeue(out _));
        queue.EnqueueBack(1);
        queue.EnqueueBack(2);
        await queue.WaitForItemAsync(IdleTimeout, default).WaitAsync(TestTimeout);
        await queue.WaitForItemAsync(IdleTimeout, default).WaitAsync(TestTimeout);
        Assert.True(queue.TryDequeue(out var first));
        Assert.Equal(1, first);
        var stillReady = queue.WaitForItemAsync(IdleTimeout, default);
        Assert.True(stillReady.IsCompletedSuccessfully);
        Assert.True(queue.TryDequeue(out var last));
        Assert.Equal(2, last);

        var next = queue.WaitForItemAsync(IdleTimeout, default);
        Assert.False(next.IsCompleted);
        queue.EnqueueFront(3);
        await next.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task Wait_cancellation_and_timeout_do_not_consume_or_complete_another_wait()
    {
        var queue = new PlayerUpdateQueue();
        using var cancel = new CancellationTokenSource();
        var waiting = queue.WaitForItemAsync(IdleTimeout, default);
        var canceled = queue.WaitForItemAsync(IdleTimeout, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(TestTimeout));
        await queue.WaitForItemAsync(TimeSpan.FromMilliseconds(1), default).WaitAsync(TestTimeout);
        await queue.WaitForItemAsync(TimeSpan.Zero, default).WaitAsync(TestTimeout);
        Assert.False(waiting.IsCompleted);

        queue.EnqueueMissingPriority(1);
        await waiting.WaitAsync(TestTimeout);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queue.WaitForItemAsync(IdleTimeout, cancel.Token));
        Assert.True(queue.TryDequeue(out var id));
        Assert.Equal(1, id);
        Assert.False(queue.TryDequeue(out _));
    }

    [Fact]
    public async Task Drain_and_refill_keep_waiters_on_their_own_nonempty_interval()
    {
        var queue = new PlayerUpdateQueue();
        var firstWait = queue.WaitForItemAsync(IdleTimeout, default);
        queue.EnqueueFront(1);
        Assert.True(queue.TryDequeue(out _));
        var secondWait = queue.WaitForItemAsync(IdleTimeout, default);
        await firstWait.WaitAsync(TestTimeout);
        Assert.False(secondWait.IsCompleted);

        queue.EnqueueBack(2);
        await secondWait.WaitAsync(TestTimeout);
        Assert.True(queue.TryDequeue(out var next));
        Assert.Equal(2, next);
    }
}
