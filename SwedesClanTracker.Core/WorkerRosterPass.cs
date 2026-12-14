namespace SwedesClanTracker.Core;

// Worker-owned, in memory only. Never reuse Temple evidence across roster
// attempts, even if the new attempt fails. Only the WOM backoff survives.
public sealed class WorkerRosterPass(TimeProvider clock)
{
    private static readonly TimeSpan ObservationBudget = TimeSpan.FromSeconds(5);
    private sealed record Owner(string Username, DateTimeOffset LastSeen, DateTimeOffset? LastSynced);
    private readonly Dictionary<int, Owner> active = [];
    private readonly HashSet<int> reconciled = [];

    public bool StatsOnly { get; private set; }
    public DateTimeOffset? RetryWomAfterUtc { get; private set; }
    public string? WomFailure { get; private set; }

    internal void Begin()
    {
        active.Clear();
        reconciled.Clear();
        StatsOnly = RetryWomAfterUtc is { } retry && clock.GetUtcNow() < retry;
        if (!StatsOnly)
        {
            WomFailure = null;
            RetryWomAfterUtc = null;
        }
    }

    // Restrict fallback to the WOM read itself, never a missed Temple
    // observation, worker shutdown, or a failing reconciliation/DB write.
    internal async Task<T?> ReadWomAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct) where T : class?
    {
        ct.ThrowIfCancellationRequested();
        if (StatsOnly) return null;
        // One deadline for both the shared cache lock and the HTTP exchange.
        // Await cancellation to completion; don't abandon a live provider task.
        using var deadline = new CancellationTokenSource(ObservationBudget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            var value = await read(linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            return value;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or
            WiseOldManRateLimitException or TimeoutException or OperationCanceledException or InvalidOperationException)
        {
            StatsOnly = true;
            WomFailure = deadline.IsCancellationRequested ? nameof(TimeoutException) : ex.GetType().Name;
            var minimum = clock.GetUtcNow().AddSeconds(30);
            RetryWomAfterUtc = ex is WiseOldManRateLimitException limit && limit.RetryAfterUtc > minimum
                ? limit.RetryAfterUtc : minimum;
            return null;
        }
    }

    internal void AuthorizePlan(IEnumerable<int> ids) => reconciled.UnionWith(ids);

    // Queue entries survive refills. A leftover stats-only turn is never
    // authority for a full sync. Priority IDs are checked against OPEN rows
    // again by the service; they cannot bypass the stats-only owner check.
    public bool CanProcess(int id, bool priority = false) =>
        StatsOnly ? active.ContainsKey(id) : reconciled.Contains(id) || priority;

    internal void Remember(Player p, bool postgres = false)
    {
        // A just-written PostgreSQL roster heartbeat round-trips at microsecond precision.
        var stored = postgres ? p.LastSeen.AddTicks(-(p.LastSeen.Ticks % 10)) : p.LastSeen;
        active[p.Id] = new(p.Username, stored, p.LastSynced);
    }

    internal bool Owns(Player p) =>
        p.Status == PlayerStatus.ACTIVE && active.TryGetValue(p.Id, out var owner) &&
        p.Username == owner.Username && p.LastSeen == owner.LastSeen && p.LastSynced == owner.LastSynced;
}
