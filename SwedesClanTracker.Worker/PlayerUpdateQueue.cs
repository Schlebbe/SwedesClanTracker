using System.Collections.Generic;

namespace SwedesClanTracker.Worker;

public interface IPlayerUpdateQueue
{
    bool HasPriorityRequests { get; }
    void EnqueueFront(int playerId, int? requestId = null);
    void EnqueueMissingPriority(int playerId, int? requestId = null);
    void EnqueueBack(int playerId);
    void SetRosterDiscoveries(IReadOnlyCollection<int> playerIds);
    bool TryDequeue(out int playerId, out int[] priorityRequestIds);
    Task WaitForItemAsync(TimeSpan timeout, CancellationToken ct);
}

public class PlayerUpdateQueue : IPlayerUpdateQueue
{
    private const int MaxReviewsWhileNormalWaiting = 2;
    private int _reviewsWhileNormalWaiting;
    private readonly HashSet<int> _rosterDiscoveries = [];
    private readonly LinkedList<int> _manualQueue = new();
    private readonly LinkedList<int> _missingQueue = new();
    private readonly LinkedList<int> _normalQueue = new();
    private readonly Dictionary<int, QueueTier> _set = [];
    private readonly Dictionary<int, HashSet<int>> _priorityRequests = [];
    private readonly object _lock = new();
    // Readiness belongs to the queue, not to individual inserts or priority upgrades.
    private TaskCompletionSource _notEmpty = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool HasPriorityRequests
    {
        get { lock (_lock) return _manualQueue.Count > 0 || _priorityRequests.Count > 0; }
    }

    private enum QueueTier
    {
        Manual,
        Missing,
        Normal
    }

    public void EnqueueFront(int playerId, int? requestId = null)
    {
        Enqueue(playerId, QueueTier.Manual, requestId);
    }

    public void EnqueueMissingPriority(int playerId, int? requestId = null)
    {
        Enqueue(playerId, QueueTier.Missing, requestId);
    }

    public void EnqueueBack(int playerId)
    {
        Enqueue(playerId, QueueTier.Normal);
    }

    public void SetRosterDiscoveries(IReadOnlyCollection<int> playerIds)
    {
        lock (_lock)
        {
            _rosterDiscoveries.Clear();
            _rosterDiscoveries.UnionWith(playerIds);
        }
    }

    private void Enqueue(int playerId, QueueTier tier, int? requestId = null)
    {
        lock (_lock)
        {
            // Coalesce duplicate notifications, not the durable requests they represent.
            if (requestId.HasValue)
            {
                if (!_priorityRequests.TryGetValue(playerId, out var ids))
                    _priorityRequests[playerId] = ids = [];
                ids.Add(requestId.Value);
            }

            if (_set.TryGetValue(playerId, out var existingTier))
            {
                if (existingTier == tier) return;
                if (existingTier < tier) return;

                var node = GetQueue(existingTier).Find(playerId);
                if (node is not null)
                {
                    GetQueue(existingTier).Remove(node);
                    if (existingTier == QueueTier.Normal && _normalQueue.Count == 0)
                        _reviewsWhileNormalWaiting = 0;
                }
            }

            var wasEmpty = _set.Count == 0;
            var targetQueue = GetQueue(tier);
            if (tier == QueueTier.Manual) targetQueue.AddFirst(playerId);
            else targetQueue.AddLast(playerId);
            _set[playerId] = tier;
            if (wasEmpty) _notEmpty.SetResult();
        }
    }

    public bool TryDequeue(out int playerId) => TryDequeue(out playerId, out _);

    public bool TryDequeue(out int playerId, out int[] priorityRequestIds)
    {
        lock (_lock)
        {
            var dequeued = TryDequeuePlayer(out playerId);
            priorityRequestIds = dequeued && _priorityRequests.Remove(playerId, out var ids) ? ids.ToArray() : [];
            return dequeued;
        }
    }

    private bool TryDequeuePlayer(out int playerId)
    {
        if (TryDequeueFrom(_manualQueue, out playerId)) return true;
        if (_normalQueue.Count == 0) return TryDequeueFrom(_missingQueue, out playerId);

        // Count attempts across roster refills, even if a provider fails after dequeue.
        if (_reviewsWhileNormalWaiting < MaxReviewsWhileNormalWaiting &&
            TryDequeueFrom(_missingQueue, out playerId))
        {
            _reviewsWhileNormalWaiting++;
            return true;
        }

        // A new name may lose rename eligibility on the next roster. Give only
        // this pass's discoveries their first attempt, without forgiving the normal turn.
        if (_rosterDiscoveries.Count != 0 && TryDequeueFrom(_missingQueue, out playerId, discoveryOnly: true))
            return true;

        _reviewsWhileNormalWaiting = 0;
        return TryDequeueFrom(_normalQueue, out playerId);
    }

    private bool TryDequeueFrom(LinkedList<int> queue, out int playerId, bool discoveryOnly = false)
    {
        var node = queue.First;
        while (discoveryOnly && node is not null && !_rosterDiscoveries.Contains(node.Value))
            node = node.Next;
        if (node is null)
        {
            playerId = 0;
            return false;
        }

        playerId = node.Value;
        queue.Remove(node);
        _rosterDiscoveries.Remove(playerId);
        _set.Remove(playerId);
        if (_set.Count == 0) _notEmpty = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return true;
    }

    private LinkedList<int> GetQueue(QueueTier tier)
    {
        return tier switch
        {
            QueueTier.Manual => _manualQueue,
            QueueTier.Missing => _missingQueue,
            _ => _normalQueue
        };
    }

    public async Task WaitForItemAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (timeout <= TimeSpan.Zero) return;
        ct.ThrowIfCancellationRequested();

        Task ready;
        lock (_lock)
        {
            ready = _notEmpty.Task;
        }

        try
        {
            await ready.WaitAsync(timeout, ct);
        }
        catch (TimeoutException)
        {
            // The worker also wakes when its next roster sync is due.
        }
    }
}
