using PhantomDM.Domain;

namespace PhantomDM.Application.Queue;

/// <summary>Queue priority. Higher values are started first.</summary>
public enum DownloadPriority
{
    Low = 0,
    Normal = 1,
    High = 2,
    Highest = 3,
}

public enum QueueItemState
{
    Queued,
    Downloading,
    Paused,
    Completed,
    Failed,
    Canceled,
}

/// <summary>One item managed by <see cref="DownloadQueueManager"/>.</summary>
public sealed class QueueItem
{
    internal QueueItem(Guid id, DownloadRequest? request, Guid? resumeDownloadId, DownloadPriority priority, long sequence)
    {
        Id = id;
        Request = request;
        ResumeDownloadId = resumeDownloadId;
        Priority = priority;
        Sequence = sequence;
    }

    /// <summary>Queue-local identity (not the persisted download id).</summary>
    public Guid Id { get; }

    /// <summary>Original request; null for items enqueued by persisted id.</summary>
    public DownloadRequest? Request { get; }

    /// <summary>Persisted download id to resume, when known.</summary>
    public Guid? ResumeDownloadId { get; internal set; }

    public DownloadPriority Priority { get; internal set; }

    public QueueItemState State { get; internal set; } = QueueItemState.Queued;

    /// <summary>Final record returned by the engine, when it completed.</summary>
    public DownloadRecord? Record { get; internal set; }

    public string? ErrorMessage { get; internal set; }

    /// <summary>Monotonic enqueue order; breaks priority ties (FIFO).</summary>
    public long Sequence { get; internal set; }

    /// <summary>True while a "start now" override lets this item run above the cap.</summary>
    public bool StartNowOverride { get; internal set; }

    internal CancellationTokenSource? Cancellation { get; set; }
    internal bool StopRequested { get; set; }
    internal Task? RunTask { get; set; }
}

public sealed class QueueItemChangedEventArgs(QueueItem item) : EventArgs
{
    public QueueItem Item { get; } = item;
}

public sealed class QueueProgressEventArgs(QueueItem item, DownloadProgress progress) : EventArgs
{
    public QueueItem Item { get; } = item;
    public DownloadProgress Progress { get; } = progress;
}

/// <summary>
/// Orchestrates an <see cref="IDownloadEngine"/> with a cap on simultaneous
/// downloads, priority ordering, and per-item pause/resume/stop.
///
/// Semantics:
/// - Items start automatically (highest priority first, FIFO within a
///   priority) whenever a slot is free, including after a running item
///   finishes, fails, or is paused/stopped.
/// - Pausing cancels the item's token; the engine persists state and throws
///   <see cref="OperationCanceledException"/>, which the queue maps to
///   <see cref="QueueItemState.Paused"/>. Resuming a paused item uses
///   <see cref="IDownloadEngine.ResumeAsync"/> when the persisted download id
///   is known (items enqueued via <see cref="EnqueueResume"/> or items that
///   completed a previous run); otherwise the original request is re-issued.
/// - <see cref="StartNow"/> starts a queued item immediately even when the
///   simultaneous cap is already reached.
/// All public members are thread-safe; events are raised outside the lock.
/// </summary>
public sealed class DownloadQueueManager
{
    private readonly IDownloadEngine _engine;
    private readonly object _gate = new();
    private readonly List<QueueItem> _items = [];
    private long _nextSequence;
    private int _maxSimultaneous;

    public DownloadQueueManager(IDownloadEngine engine, int maxSimultaneous = 3)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        if (maxSimultaneous < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSimultaneous), "At least one simultaneous download is required.");
        }

        _maxSimultaneous = maxSimultaneous;
    }

    public event EventHandler<QueueItemChangedEventArgs>? ItemChanged;
    public event EventHandler<QueueProgressEventArgs>? ProgressChanged;

    public int MaxSimultaneous
    {
        get { lock (_gate) { return _maxSimultaneous; } }
    }

    public int RunningCount
    {
        get { lock (_gate) { return _items.Count(i => i.State == QueueItemState.Downloading); } }
    }

    /// <summary>Snapshot of all items in queue order (priority, then FIFO).</summary>
    public IReadOnlyList<QueueItem> Items
    {
        get { lock (_gate) { return OrderedLocked().ToList(); } }
    }

    public QueueItem? GetItem(Guid id)
    {
        lock (_gate) { return _items.FirstOrDefault(i => i.Id == id); }
    }

    public Guid Enqueue(DownloadRequest request, DownloadPriority priority = DownloadPriority.Normal)
    {
        ArgumentNullException.ThrowIfNull(request);
        QueueItem item;
        lock (_gate)
        {
            item = new QueueItem(Guid.NewGuid(), request, null, priority, _nextSequence++);
            _items.Add(item);
        }

        RaiseChanged(item);
        Pump();
        return item.Id;
    }

    /// <summary>Enqueues resuming an already-persisted download by its id.</summary>
    public Guid EnqueueResume(Guid downloadId, DownloadPriority priority = DownloadPriority.Normal)
    {
        QueueItem item;
        lock (_gate)
        {
            item = new QueueItem(Guid.NewGuid(), null, downloadId, priority, _nextSequence++);
            _items.Add(item);
        }

        RaiseChanged(item);
        Pump();
        return item.Id;
    }

    public void SetMaxSimultaneous(int maxSimultaneous)
    {
        if (maxSimultaneous < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSimultaneous), "At least one simultaneous download is required.");
        }

        lock (_gate) { _maxSimultaneous = maxSimultaneous; }
        Pump();
    }

    public void SetPriority(Guid id, DownloadPriority priority)
    {
        QueueItem? item;
        lock (_gate)
        {
            item = FindLocked(id);
            if (item is not null)
            {
                item.Priority = priority;
            }
        }

        if (item is not null)
        {
            RaiseChanged(item);
            Pump();
        }
    }

    /// <summary>Moves a queued item ahead of every other queued item.</summary>
    public void MoveToTop(Guid id) => Reorder(id, toTop: true);

    /// <summary>Moves a queued item behind every other queued item.</summary>
    public void MoveToBottom(Guid id) => Reorder(id, toTop: false);

    private void Reorder(Guid id, bool toTop)
    {
        QueueItem? item;
        lock (_gate)
        {
            item = FindLocked(id);
            if (item is null || item.State != QueueItemState.Queued)
            {
                return;
            }

            // Renumber sequences so this item sorts first/last within its
            // priority, and bump priority so it wins across priorities too.
            if (toTop)
            {
                item.Priority = DownloadPriority.Highest;
                item.Sequence = _items.Min(i => i.Sequence) - 1;
            }
            else
            {
                item.Priority = DownloadPriority.Low;
                item.Sequence = _items.Max(i => i.Sequence) + 1;
            }
        }

        RaiseChanged(item);
        Pump();
    }

    /// <summary>
    /// Starts a queued/paused item right away, bypassing the simultaneous cap.
    /// Returns false when the item is not in a startable state.
    /// </summary>
    public bool StartNow(Guid id)
    {
        QueueItem? item;
        lock (_gate)
        {
            item = FindLocked(id);
            if (item is null || item.State is not (QueueItemState.Queued or QueueItemState.Paused))
            {
                return false;
            }

            item.StartNowOverride = true;
            item.State = QueueItemState.Queued;
            item.StopRequested = false;
        }

        RaiseChanged(item);
        Pump();
        return true;
    }

    /// <summary>Pauses one item. Queued items simply stay queued-but-held as Paused.</summary>
    public async Task PauseAsync(Guid id, CancellationToken cancellationToken = default)
    {
        QueueItem? item;
        Task? runTask;
        lock (_gate)
        {
            item = FindLocked(id);
            if (item is null)
            {
                return;
            }

            if (item.State == QueueItemState.Queued)
            {
                item.State = QueueItemState.Paused;
                item.StartNowOverride = false;
                runTask = null;
            }
            else if (item.State == QueueItemState.Downloading)
            {
                item.StopRequested = false;
                item.Cancellation?.Cancel();
                runTask = item.RunTask;
            }
            else
            {
                return;
            }
        }

        RaiseChanged(item);
        if (runTask is not null)
        {
            await runTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        Pump();
    }

    /// <summary>Re-queues a paused/failed/canceled item so it can run again.</summary>
    public bool Resume(Guid id)
    {
        QueueItem? item;
        lock (_gate)
        {
            item = FindLocked(id);
            if (item is null || item.State is not (QueueItemState.Paused or QueueItemState.Failed or QueueItemState.Canceled))
            {
                return false;
            }

            item.State = QueueItemState.Queued;
            item.StopRequested = false;
            item.ErrorMessage = null;
        }

        RaiseChanged(item);
        Pump();
        return true;
    }

    /// <summary>Stops one item; it will not auto-restart (use Resume to revive).</summary>
    public async Task StopAsync(Guid id, CancellationToken cancellationToken = default)
    {
        QueueItem? item;
        Task? runTask;
        lock (_gate)
        {
            item = FindLocked(id);
            if (item is null || item.State is QueueItemState.Completed or QueueItemState.Canceled)
            {
                return;
            }

            item.StopRequested = true;
            item.StartNowOverride = false;
            if (item.State == QueueItemState.Downloading)
            {
                item.Cancellation?.Cancel();
                runTask = item.RunTask;
            }
            else
            {
                item.State = QueueItemState.Canceled;
                runTask = null;
            }
        }

        RaiseChanged(item);
        if (runTask is not null)
        {
            await runTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        Pump();
    }

    public async Task PauseAllAsync(CancellationToken cancellationToken = default)
    {
        List<Guid> ids;
        lock (_gate)
        {
            ids = _items
                .Where(i => i.State is QueueItemState.Queued or QueueItemState.Downloading)
                .Select(i => i.Id)
                .ToList();
        }

        foreach (var id in ids)
        {
            await PauseAsync(id, cancellationToken).ConfigureAwait(false);
        }
    }

    public void ResumeAll()
    {
        List<QueueItem> changed;
        lock (_gate)
        {
            changed = _items.Where(i => i.State == QueueItemState.Paused).ToList();
            foreach (var item in changed)
            {
                item.State = QueueItemState.Queued;
                item.StopRequested = false;
            }
        }

        foreach (var item in changed)
        {
            RaiseChanged(item);
        }

        Pump();
    }

    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        List<Guid> ids;
        lock (_gate)
        {
            ids = _items
                .Where(i => i.State is QueueItemState.Queued or QueueItemState.Downloading or QueueItemState.Paused)
                .Select(i => i.Id)
                .ToList();
        }

        foreach (var id in ids)
        {
            await StopAsync(id, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Removes a non-running item from the queue.</summary>
    public bool Remove(Guid id)
    {
        QueueItem? item;
        lock (_gate)
        {
            item = FindLocked(id);
            if (item is null || item.State == QueueItemState.Downloading)
            {
                return false;
            }

            _items.Remove(item);
        }

        RaiseChanged(item);
        return true;
    }

    /// <summary>Completes when nothing is downloading or waiting to start.</summary>
    public async Task WaitForIdleAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task[] running;
            lock (_gate)
            {
                running = _items
                    .Where(i => i.State == QueueItemState.Downloading && i.RunTask is not null)
                    .Select(i => i.RunTask!)
                    .ToArray();
                var anyQueued = _items.Any(i => i.State == QueueItemState.Queued);
                if (running.Length == 0 && !anyQueued)
                {
                    return;
                }
            }

            if (running.Length == 0)
            {
                Pump();
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
                continue;
            }

            await Task.WhenAny(running).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------- internals

    private QueueItem? FindLocked(Guid id) => _items.FirstOrDefault(i => i.Id == id);

    private IEnumerable<QueueItem> OrderedLocked() =>
        _items.OrderByDescending(i => i.Priority).ThenBy(i => i.Sequence);

    private void RaiseChanged(QueueItem item) =>
        ItemChanged?.Invoke(this, new QueueItemChangedEventArgs(item));

    /// <summary>Starts queued items while slots (or start-now overrides) allow.</summary>
    private void Pump()
    {
        List<QueueItem> toStart = [];
        lock (_gate)
        {
            var running = _items.Count(i => i.State == QueueItemState.Downloading);
            foreach (var item in OrderedLocked().Where(i => i.State == QueueItemState.Queued))
            {
                if (item.StartNowOverride || running < _maxSimultaneous)
                {
                    item.State = QueueItemState.Downloading;
                    item.Cancellation = new CancellationTokenSource();
                    running++;
                    toStart.Add(item);
                }
            }
        }

        foreach (var item in toStart)
        {
            RaiseChanged(item);
            var task = Task.Run(() => RunItemAsync(item));
            lock (_gate) { item.RunTask = task; }
        }
    }

    private async Task RunItemAsync(QueueItem item)
    {
        var progress = new Progress<DownloadProgress>(p =>
            ProgressChanged?.Invoke(this, new QueueProgressEventArgs(item, p)));
        try
        {
            var token = item.Cancellation!.Token;
            DownloadRecord record;
            if (item.ResumeDownloadId is { } resumeId)
            {
                record = await _engine.ResumeAsync(resumeId, progress, token).ConfigureAwait(false);
            }
            else
            {
                record = await _engine.DownloadAsync(item.Request!, progress, token).ConfigureAwait(false);
            }

            lock (_gate)
            {
                item.Record = record;
                item.ResumeDownloadId = record.Id;
                item.State = QueueItemState.Completed;
                item.ErrorMessage = null;
            }
        }
        catch (OperationCanceledException) when (item.Cancellation?.IsCancellationRequested == true)
        {
            lock (_gate)
            {
                item.State = item.StopRequested ? QueueItemState.Canceled : QueueItemState.Paused;
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                item.State = QueueItemState.Failed;
                item.ErrorMessage = ex.Message;
            }
        }
        finally
        {
            lock (_gate)
            {
                item.StartNowOverride = false;
                item.Cancellation?.Dispose();
                item.Cancellation = null;
            }

            RaiseChanged(item);
            Pump();
        }
    }
}

