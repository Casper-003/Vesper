namespace Vesper.Core;

public enum LibraryEnrichmentKind { Local, Online }

public enum LibraryEnrichmentOutcome
{
    Completed = 0,
    Retry = 1,
    /// <summary>Deterministic missing (404/410, NotFound, confirmed absent): closes out immediately with no retry.</summary>
    DeterministicMissing = 2
}

public sealed record LibraryEnrichmentWork(string SongId, string Key,
    Func<LibraryEnrichmentTicket, Task<LibraryEnrichmentOutcome>> Process);

public sealed record LibraryEnrichmentState(int ActiveCount, int PendingCount, int WaitingRetryCount, int CompletedCount)
{
    /// <summary>Entries silently paused for this session after exhausting transient retries.</summary>
    public int PausedCount { get; init; }
    public bool IsBusy => ActiveCount > 0 || PendingCount > 0;
}

/// <summary>Check publication authority at the actual write boundary, including work that ignores cancellation.</summary>
public sealed class LibraryEnrichmentTicket
{
    private readonly Func<bool> isCurrent;
    private readonly Func<Action, bool> publish;
    internal LibraryEnrichmentTicket(string songId, string key, CancellationToken token, Func<bool> isCurrent, Func<Action, bool> publish)
    { SongId = songId; Key = key; CancellationToken = token; this.isCurrent = isCurrent; this.publish = publish; }
    public string SongId { get; }
    public string Key { get; }
    public CancellationToken CancellationToken { get; }
    public bool IsCurrent => isCurrent();
    public bool TryPublish(Action action) => publish(action);
}

/// <summary>
/// Independent bounded local/online lanes. Synchronize supplies a lane's entire current eligible library,
/// not just visible rows. Delegates and StateChanged run on arbitrary threads; UI hosts dispatch their work.
/// Successful and deterministic-missing keys close out immediately. Transient failures use exponential backoff
/// with a strict per-session retry cap, then pause silently and leave the active/retry queue.
/// </summary>
public sealed class LibraryEnrichmentQueue : IDisposable
{
    private enum WorkState { Pending, Running, Waiting, Completed, Paused, Cancelled }

    private sealed class Entry
    {
        public Entry(LibraryEnrichmentWork work) { Work = work; Token = Cancellation.Token; }
        public LibraryEnrichmentWork Work { get; }
        public CancellationTokenSource Cancellation { get; } = new();
        public CancellationToken Token { get; }
        public WorkState State { get; set; }
        public DateTimeOffset RetryAt { get; set; }
        public int RetryCount { get; set; }
        public bool Retired { get; set; }
    }

    private sealed class Lane(int concurrency)
    {
        public int Concurrency { get; } = concurrency;
        public bool IsPaused { get; set; }
        public int Active { get; set; }
        public int PendingCount { get; set; }
        public int WaitingCount { get; set; }
        public int CompletedCount { get; set; }
        public int PausedCount { get; set; }
        public Dictionary<string, Entry> Entries { get; } = new(StringComparer.Ordinal);
        public Queue<Entry> Pending { get; } = new();
    }

    private readonly object gate = new();
    private readonly Lane local, online;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan[] backoffDelays;
    private readonly int maxRetriesPerSession;
    private readonly ITimer retryTimer;
    private readonly PriorityQueue<(Lane Lane, Entry Entry, DateTimeOffset At), DateTimeOffset> retries = new();
    private DateTimeOffset? scheduledRetry;
    private TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool disposed;

    public LibraryEnrichmentQueue(
        int localConcurrency = 2,
        int onlineConcurrency = 1,
        TimeSpan? retryDelay = null,
        TimeProvider? timeProvider = null,
        int maxRetriesPerSession = EnrichmentRetryPolicy.MaxTransientRetriesPerSession,
        IReadOnlyList<TimeSpan>? retryBackoffDelays = null)
    {
        if (localConcurrency <= 0) throw new ArgumentOutOfRangeException(nameof(localConcurrency));
        if (onlineConcurrency <= 0) throw new ArgumentOutOfRangeException(nameof(onlineConcurrency));
        if (maxRetriesPerSession < 0) throw new ArgumentOutOfRangeException(nameof(maxRetriesPerSession));

        if (retryBackoffDelays is not null)
        {
            if (retryBackoffDelays.Count == 0 || retryBackoffDelays.Any(delay => delay <= TimeSpan.Zero))
                throw new ArgumentOutOfRangeException(nameof(retryBackoffDelays));
            backoffDelays = retryBackoffDelays.ToArray();
        }
        else if (retryDelay is { } explicitDelay)
        {
            if (explicitDelay <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(retryDelay));
            backoffDelays = [explicitDelay, TimeSpan.FromTicks(checked(explicitDelay.Ticks * 5))];
        }
        else
        {
            backoffDelays = EnrichmentRetryPolicy.TransientBackoffDelays.ToArray();
        }

        this.maxRetriesPerSession = maxRetriesPerSession;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        local = new(localConcurrency);
        online = new(onlineConcurrency);
        idle.TrySetResult();
        retryTimer = this.timeProvider.CreateTimer(_ => RetryDue(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public event EventHandler? StateChanged;

    public LibraryEnrichmentState State(LibraryEnrichmentKind kind)
    { lock (gate) return ReadState(GetLane(kind)); }

    public bool IsLanePaused(LibraryEnrichmentKind kind)
    { lock (gate) return GetLane(kind).IsPaused; }

    public int ActiveCount { get { lock (gate) return local.Active + online.Active; } }
    public int PendingCount { get { lock (gate) return ReadState(local).PendingCount + ReadState(online).PendingCount; } }
    public bool IsBusy { get { lock (gate) return !disposed && (IsLaneBusyLocked(local) || IsLaneBusyLocked(online)); } }

    /// <summary>Wait for running/ready work on unpaused lanes only. Delayed retries, paused entries, and later work are excluded.</summary>
    public Task WhenIdleAsync()
    { lock (gate) return disposed ? Task.CompletedTask : idle.Task; }

    public void SetLanePaused(LibraryEnrichmentKind kind, bool paused, bool cancelActive = false)
    {
        var retired = new List<Entry>();
        bool changed = false;
        List<(Lane Lane, Entry Entry)> start;
        lock (gate)
        {
            if (disposed) return;
            Lane lane = GetLane(kind);
            if (lane.IsPaused != paused)
            {
                lane.IsPaused = paused;
                changed = true;
            }
            if (paused && cancelActive)
            {
                var running = lane.Entries.Values.Where(e => e.State == WorkState.Running).ToArray();
                foreach (var entry in running)
                {
                    entry.Retired = true;
                    retired.Add(entry);
                    var replacement = new Entry(entry.Work);
                    lane.Entries[entry.Work.SongId] = replacement;
                    lane.Pending.Enqueue(replacement);
                    lane.PendingCount++;
                    changed = true;
                }
            }
            start = PumpLocked();
            UpdateTimerLocked();
            UpdateIdleLocked();
        }
        foreach (var entry in retired) _ = CancelRetiredAsync(entry);
        Start(start);
        if (changed || start.Count > 0) RaiseChanged();
    }

    /// <summary>Re-queues paused or waiting-retry entries on a lane (e.g., on explicit user refresh or reconnect).</summary>
    public void ResetPaused(LibraryEnrichmentKind kind, string? songId = null)
    {
        bool changed = false;
        List<(Lane Lane, Entry Entry)> start;
        lock (gate)
        {
            if (disposed) return;
            Lane lane = GetLane(kind);
            IEnumerable<Entry> targets = string.IsNullOrWhiteSpace(songId)
                ? lane.Entries.Values
                : lane.Entries.TryGetValue(songId, out var single) ? [single] : [];
            foreach (var entry in targets)
            {
                if (entry.State is not (WorkState.Paused or WorkState.Waiting)) continue;
                entry.RetryCount = 0;
                entry.RetryAt = default;
                SetState(lane, entry, WorkState.Pending);
                lane.Pending.Enqueue(entry);
                changed = true;
            }
            start = PumpLocked();
            UpdateTimerLocked();
            UpdateIdleLocked();
        }
        Start(start);
        if (changed || start.Count > 0) RaiseChanged();
    }

    /// <summary>Removes a song's entry from a lane so the next Synchronize executes it fresh regardless of unchanged key.</summary>
    public void ClearEntry(LibraryEnrichmentKind kind, string songId)
    {
        if (string.IsNullOrWhiteSpace(songId)) return;
        Entry? retired = null;
        List<(Lane Lane, Entry Entry)> start;
        lock (gate)
        {
            if (disposed) return;
            Lane lane = GetLane(kind);
            if (!lane.Entries.TryGetValue(songId, out var existing)) return;
            SetState(lane, existing, WorkState.Cancelled);
            lane.Entries.Remove(songId);
            existing.Retired = true;
            retired = existing;
            var pending = lane.Pending.Where(entry => IsCurrentLocked(lane, entry) && entry.State == WorkState.Pending).ToArray();
            lane.Pending.Clear();
            foreach (var entry in pending) lane.Pending.Enqueue(entry);
            start = PumpLocked();
            UpdateTimerLocked();
            UpdateIdleLocked();
        }
        if (retired is not null) _ = CancelRetiredAsync(retired);
        Start(start);
        RaiseChanged();
    }

    public void Synchronize(LibraryEnrichmentKind kind, IEnumerable<LibraryEnrichmentWork> work)
    {
        var desired = new Dictionary<string, LibraryEnrichmentWork>(StringComparer.Ordinal);
        foreach (var item in work)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(item.SongId);
            ArgumentException.ThrowIfNullOrWhiteSpace(item.Key);
            ArgumentNullException.ThrowIfNull(item.Process);
            if (!desired.TryAdd(item.SongId, item) && desired[item.SongId].Key != item.Key)
                throw new ArgumentException("同一曲目在一次队列快照中具有多个当前版本。", nameof(work));
        }
        var retired = new List<Entry>();
        bool changed = false;
        List<(Lane Lane, Entry Entry)> start;
        lock (gate)
        {
            if (disposed) return;
            Lane lane = GetLane(kind);
            foreach (var pair in lane.Entries.ToArray())
            {
                if (!desired.TryGetValue(pair.Key, out var replacement) || pair.Value.Work.Key != replacement.Key)
                {
                    SetState(lane, pair.Value, WorkState.Cancelled);
                    lane.Entries.Remove(pair.Key); pair.Value.Retired = true; retired.Add(pair.Value); changed = true;
                }
            }
            foreach (var item in desired.Values)
            {
                if (lane.Entries.ContainsKey(item.SongId)) continue;
                var entry = new Entry(item); lane.Entries.Add(item.SongId, entry); lane.Pending.Enqueue(entry);
                lane.PendingCount++; changed = true;
            }
            if (retired.Count > 0)
            {
                // Release obsolete queued closures even when an old running delegate ignores cancellation.
                var pending = lane.Pending.Where(entry => IsCurrentLocked(lane, entry) && entry.State == WorkState.Pending).ToArray();
                lane.Pending.Clear(); foreach (var entry in pending) lane.Pending.Enqueue(entry);
            }
            start = PumpLocked();
            UpdateTimerLocked(); UpdateIdleLocked();
        }
        foreach (var entry in retired) _ = CancelRetiredAsync(entry);
        Start(start); if (changed || start.Count > 0) RaiseChanged();
    }

    public void Prioritize(LibraryEnrichmentKind kind, IReadOnlyList<string> songIds)
    {
        if (songIds is null || songIds.Count == 0) return;
        lock (gate)
        {
            if (disposed) return;
            Lane lane = GetLane(kind);
            if (lane.Pending.Count <= 1) return;
            var rank = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < songIds.Count; i++)
                if (!string.IsNullOrWhiteSpace(songIds[i])) rank.TryAdd(songIds[i], i);
            if (rank.Count == 0) return;
            var prioritized = new List<Entry>();
            var remaining = new List<Entry>();
            while (lane.Pending.TryDequeue(out var entry))
            {
                if (!IsCurrentLocked(lane, entry) || entry.State != WorkState.Pending) continue;
                if (rank.ContainsKey(entry.Work.SongId)) prioritized.Add(entry);
                else remaining.Add(entry);
            }
            if (prioritized.Count > 1)
                prioritized.Sort((left, right) => rank[left.Work.SongId].CompareTo(rank[right.Work.SongId]));
            foreach (var entry in prioritized) lane.Pending.Enqueue(entry);
            foreach (var entry in remaining) lane.Pending.Enqueue(entry);
        }
    }

    private List<(Lane Lane, Entry Entry)> PumpLocked()
    {
        var start = new List<(Lane, Entry)>();
        foreach (var lane in new[] { local, online })
        {
            if (lane.IsPaused) continue;
            while (!disposed && lane.Active < lane.Concurrency && lane.Pending.TryDequeue(out var entry))
            {
                if (!IsCurrentLocked(lane, entry) || entry.State != WorkState.Pending) continue;
                SetState(lane, entry, WorkState.Running); lane.Active++; start.Add((lane, entry));
            }
        }
        return start;
    }

    private void Start(List<(Lane Lane, Entry Entry)> work)
    { foreach (var item in work) _ = Task.Run(() => RunAsync(item.Lane, item.Entry)); }

    private async Task RunAsync(Lane lane, Entry entry)
    {
        var token = entry.Token;
        var ticket = new LibraryEnrichmentTicket(entry.Work.SongId, entry.Work.Key, token,
            () => { lock (gate) return CanPublishLocked(lane, entry); },
            action => { lock (gate) { if (!CanPublishLocked(lane, entry)) return false; action(); return true; } });
        LibraryEnrichmentOutcome outcome = LibraryEnrichmentOutcome.Completed;
        bool cancelled = false;
        try
        {
            token.ThrowIfCancellationRequested();
            outcome = await entry.Work.Process(ticket).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { cancelled = true; }
        catch (Exception) { outcome = LibraryEnrichmentOutcome.Retry; }
        List<(Lane Lane, Entry Entry)> start;
        lock (gate)
        {
            lane.Active--;
            if (IsCurrentLocked(lane, entry))
            {
                if (cancelled || token.IsCancellationRequested)
                {
                    SetState(lane, entry, WorkState.Cancelled);
                }
                else if (outcome == LibraryEnrichmentOutcome.Retry)
                {
                    entry.RetryCount++;
                    if (entry.RetryCount <= maxRetriesPerSession)
                    {
                        TimeSpan delay = backoffDelays[Math.Min(entry.RetryCount - 1, backoffDelays.Length - 1)];
                        SetState(lane, entry, WorkState.Waiting);
                        entry.RetryAt = timeProvider.GetUtcNow() + delay;
                        retries.Enqueue((lane, entry, entry.RetryAt), entry.RetryAt);
                    }
                    else
                    {
                        // Retry limit reached for this session: pause silently and exit the active/retry queue.
                        entry.RetryAt = default;
                        SetState(lane, entry, WorkState.Paused);
                    }
                }
                else
                {
                    // Completed or DeterministicMissing: immediately close out with no retry.
                    entry.RetryAt = default;
                    SetState(lane, entry, WorkState.Completed);
                }
            }
            start = PumpLocked();
            if (!disposed) UpdateTimerLocked();
            UpdateIdleLocked();
        }
        Start(start); RaiseChanged();
    }

    private bool CanPublishLocked(Lane lane, Entry entry) => IsCurrentLocked(lane, entry)
        && entry.State == WorkState.Running && !entry.Token.IsCancellationRequested;
    private bool IsCurrentLocked(Lane lane, Entry entry) => !disposed && !entry.Retired
        && lane.Entries.TryGetValue(entry.Work.SongId, out var current) && ReferenceEquals(current, entry);

    private void RetryDue()
    {
        List<(Lane Lane, Entry Entry)> start;
        lock (gate)
        {
            if (disposed) return;
            scheduledRetry = null;
            DateTimeOffset now = timeProvider.GetUtcNow();
            PruneRetriesLocked();
            while (retries.TryPeek(out var waiting, out var at) && at <= now)
            {
                retries.Dequeue();
                if (IsCurrentLocked(waiting.Lane, waiting.Entry) && waiting.Entry.State == WorkState.Waiting && waiting.Entry.RetryAt == waiting.At)
                { SetState(waiting.Lane, waiting.Entry, WorkState.Pending); waiting.Lane.Pending.Enqueue(waiting.Entry); }
                PruneRetriesLocked();
            }
            start = PumpLocked(); UpdateTimerLocked(); UpdateIdleLocked();
        }
        Start(start); RaiseChanged();
    }

    private void UpdateTimerLocked()
    {
        PruneRetriesLocked();
        DateTimeOffset? next = retries.TryPeek(out _, out var at) ? at : null;
        if (next == scheduledRetry) return;
        scheduledRetry = next;
        var delay = next is { } scheduledAt ? scheduledAt - timeProvider.GetUtcNow() : Timeout.InfiniteTimeSpan;
        if (next is not null && delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        retryTimer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private static bool IsLaneBusyLocked(Lane lane) => lane.Active > 0 || (!lane.IsPaused && lane.PendingCount > 0);

    private void UpdateIdleLocked()
    {
        if (disposed || !(IsLaneBusyLocked(local) || IsLaneBusyLocked(online))) idle.TrySetResult();
        else if (idle.Task.IsCompleted) idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void PruneRetriesLocked()
    {
        while (retries.TryPeek(out var waiting, out _) && (!IsCurrentLocked(waiting.Lane, waiting.Entry)
            || waiting.Entry.State != WorkState.Waiting || waiting.Entry.RetryAt != waiting.At)) retries.Dequeue();
    }

    private static void SetState(Lane lane, Entry entry, WorkState state)
    {
        switch (entry.State)
        {
            case WorkState.Pending: lane.PendingCount--; break;
            case WorkState.Waiting: lane.WaitingCount--; break;
            case WorkState.Completed: lane.CompletedCount--; break;
            case WorkState.Paused: lane.PausedCount--; break;
        }
        entry.State = state;
        switch (state)
        {
            case WorkState.Pending: lane.PendingCount++; break;
            case WorkState.Waiting: lane.WaitingCount++; break;
            case WorkState.Completed: lane.CompletedCount++; break;
            case WorkState.Paused: lane.PausedCount++; break;
        }
    }

    private static LibraryEnrichmentState ReadState(Lane lane) =>
        new(lane.Active, lane.PendingCount, lane.WaitingCount, lane.CompletedCount) { PausedCount = lane.PausedCount };

    private Lane GetLane(LibraryEnrichmentKind kind) => kind switch
    { LibraryEnrichmentKind.Local => local, LibraryEnrichmentKind.Online => online, _ => throw new ArgumentOutOfRangeException(nameof(kind)) };

    private static async Task CancelRetiredAsync(Entry entry)
    {
        try { await entry.Cancellation.CancelAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { /* A client's cancellation callback must not break queue retirement. */ }
        finally { entry.Cancellation.Dispose(); }
    }

    private void RaiseChanged()
    {
        if (StateChanged is not { } handlers) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
            try { handler(this, EventArgs.Empty); } catch (Exception) { /* Observers cannot strand a reserved worker slot. */ }
    }

    public void Dispose()
    {
        Entry[] retired;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            retired = local.Entries.Values.Concat(online.Entries.Values).ToArray();
            foreach (var entry in retired) entry.Retired = true;
            local.Entries.Clear(); online.Entries.Clear(); local.Pending.Clear(); online.Pending.Clear();
            local.PendingCount = online.PendingCount = local.WaitingCount = online.WaitingCount = local.CompletedCount = online.CompletedCount = local.PausedCount = online.PausedCount = 0;
            retries.Clear();
            UpdateIdleLocked();
        }
        retryTimer.Dispose();
        foreach (var entry in retired) _ = CancelRetiredAsync(entry);
        RaiseChanged();
    }
}
