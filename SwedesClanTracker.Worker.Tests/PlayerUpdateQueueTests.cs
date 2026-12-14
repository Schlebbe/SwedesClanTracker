using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Worker.Tests;

public sealed class PlayerUpdateQueueTests
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void Repeated_roster_refills_with_three_persistent_missing_players_advance_normal_fifo()
    {
        var queue = new PlayerUpdateQueue();
        var oldestFirst = new List<int> { 1, 2, 3, 10, 11, 12, 13 };
        var attempts = new List<int>();
        for (var pass = 0; pass < 4; pass++)
        {
            // IDs 1-3 stay in Temple but absent from WOM on every roster pass.
            foreach (var id in oldestFirst)
            {
                if (id <= 3) queue.EnqueueMissingPriority(id);
                else queue.EnqueueBack(id);
            }

            // At default pacing, early successful attempts start at 0, 24 and 48s.
            // The worker checks the roster deadline again before the fourth attempt.
            for (var slot = 0; slot < 3; slot++)
            {
                var id = Dequeue(queue);
                attempts.Add(id);
                oldestFirst.Remove(id);
                oldestFirst.Add(id);
            }
        }

        Assert.Equal(new[] { 1, 2, 10, 3, 1, 11, 2, 3, 12, 1, 2, 13 }, attempts);
    }

    [Fact]
    public void Manual_upgrades_and_requeued_attempts_do_not_restart_the_review_burst()
    {
        var queue = new PlayerUpdateQueue();
        foreach (var id in new[] { 10, 11, 12 }) queue.EnqueueBack(id);
        foreach (var id in new[] { 1, 2, 3, 4 }) queue.EnqueueMissingPriority(id);

        Assert.Equal(1, Dequeue(queue));
        queue.EnqueueFront(10);
        Assert.Equal(10, Dequeue(queue));
        Assert.Equal(2, Dequeue(queue));

        // Failed attempts can return on the next scan. A missing/new /update
        // also uses this review tier; only manual-front work can jump the turn.
        queue.EnqueueMissingPriority(1);
        queue.EnqueueMissingPriority(2);
        queue.EnqueueFront(3);
        queue.EnqueueBack(11);
        foreach (var expected in new[] { 3, 11, 4, 1, 12, 2 })
            Assert.Equal(expected, Dequeue(queue));
        Assert.False(queue.TryDequeue(out _));
    }

    [Fact]
    public void Reviews_run_freely_until_normal_work_returns_with_a_fresh_burst()
    {
        var queue = new PlayerUpdateQueue();
        queue.EnqueueBack(10);
        foreach (var id in new[] { 1, 2, 3, 4, 5, 6, 7, 8 }) queue.EnqueueMissingPriority(id);
        Assert.Equal(1, Dequeue(queue));
        Assert.Equal(2, Dequeue(queue));
        queue.EnqueueFront(10); // No normal work remains.
        foreach (var expected in new[] { 10, 3, 4, 5 })
            Assert.Equal(expected, Dequeue(queue));

        queue.EnqueueBack(11);
        foreach (var expected in new[] { 6, 7, 11, 8 })
            Assert.Equal(expected, Dequeue(queue));
        Assert.False(queue.TryDequeue(out _));
    }

    [Fact]
    public void Discovery_gets_one_attempt_before_an_owed_normal_turn_even_if_manually_upgraded()
    {
        var queue = new PlayerUpdateQueue();
        queue.EnqueueBack(10);
        foreach (var id in new[] { 1, 2, 3, 4, 5, 6 }) queue.EnqueueMissingPriority(id);
        queue.SetRosterDiscoveries([4, 5, 6]);
        Assert.Equal(1, Dequeue(queue));
        Assert.Equal(2, Dequeue(queue));
        queue.EnqueueFront(6);
        Assert.Equal(6, Dequeue(queue));
        Assert.Equal(4, Dequeue(queue));
        queue.EnqueueMissingPriority(6);
        queue.EnqueueMissingPriority(4);
        foreach (var expected in new[] { 5, 10, 3, 6, 4 })
            Assert.Equal(expected, Dequeue(queue));
        Assert.False(queue.TryDequeue(out _));
    }

    private static int Dequeue(PlayerUpdateQueue queue)
    {
        Assert.True(queue.TryDequeue(out var id));
        return id;
    }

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
