using SpLink.Protocol.Transport;

namespace SpLink.Protocol;

public sealed record SpProSnapshot(
    DateTimeOffset TakenAt, SpProLiveReading? Live, DateTime? InverterClock, string? Error,
    SpProUnitInfo? Unit = null, double? ClockDriftSeconds = null, DateTimeOffset? ClockReadAt = null,
    HostClockStatus? HostClock = null, SpProTodayReading? Today = null, DateTimeOffset? TodayReadAt = null,
    IReadOnlyList<SpProBlockReading>? Blocks = null, DateTimeOffset? BlocksReadAt = null,
    IReadOnlyList<SpProLogUpdate>? Logs = null, DateTimeOffset? LogsCheckedAt = null,
    DateTimeOffset? LiveReadAt = null)
{
    public bool Healthy => Error is null && Live is not null;
}

/// <summary>
/// An on-demand SP PRO session.
/// <para>
/// Nothing is read until something asks, so an idle bridge puts no traffic on the inverter. The serial
/// link is expensive to establish (auto-baud plus the login handshake), so once connected the session is
/// kept warm while requests keep arriving and is dropped after <see cref="IdleTimeout"/> of quiet. That
/// also releases the port — the SP PRO admits only one session at a time, so an idle bridge no longer
/// blocks SP LINK or any other tool from connecting.
/// </para>
/// <para>
/// Stuck reads heal themselves. Every round trip has a hard deadline (<see cref="RoundTripDeadline"/>)
/// that holds even if the transport ignores cancellation, and <see cref="RunSupervisorAsync"/> watches
/// the session lock: held for <see cref="LockLimit"/> without a completed round trip, the connection is
/// dropped, the lock is released under the stuck caller (which fails cleanly) and the next request
/// reconnects. The old connection is always closed before a new one is opened.
/// </para>
/// </summary>
public sealed class SpProSession : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<ISpProTransport>> _openTransport;
    private readonly string _password;

    /// <summary>Owns the link: whoever holds it may put a frame on the wire. One holder at a time.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);
    /// <summary>Serialises full reads among themselves, so they can lend the link out without racing each other.</summary>
    private readonly SemaphoreSlim _fullGate = new(1, 1);
    /// <summary>Fast reads waiting for the link; a full read hands it over between round trips while this is non-zero.</summary>
    private int _fastWaiting;
    /// <summary>True while a full read holds the link and may lend it out. Only touched by the holder of <see cref="_gate"/>.</summary>
    private bool _fullMayYield;
    /// <summary>The full read in progress, whose turn on the link is lent out and taken back.</summary>
    private LinkOperation? _fullOp;
    /// <summary>The current holder of <see cref="_gate"/>, for the supervisor and /health.</summary>
    private volatile Lease? _lease;

    private volatile SpProClient? _client;
    /// <summary>A connection still logging in: not usable yet, but it is a socket the supervisor may have to close.</summary>
    private volatile SpProClient? _handshaking;
    /// <summary>Connections being torn down off the request path. No new one is opened until they are gone.</summary>
    private Task _teardown = Task.CompletedTask;
    private readonly object _teardownLock = new();

    private SpProSnapshot? _cached;
    private DateTimeOffset _lastUsed = DateTimeOffset.MinValue;
    private DateTime? _clock;
    private DateTimeOffset _clockReadAt = DateTimeOffset.MinValue;
    private double? _clockDriftSeconds;
    private readonly HostClockProbe _hostClock = new();
    private SpProTodayReading? _today;
    private DateTimeOffset _todayReadAt = DateTimeOffset.MinValue;
    private IReadOnlyList<SpProBlockReading>? _blocks;
    private DateTimeOffset _blocksReadAt = DateTimeOffset.MinValue;
    private SpProFastReading? _fast;
    private SpProLiveReading? _live;
    private DateTimeOffset _liveReadAt = DateTimeOffset.MinValue;
    private SpProLogWatcher? _logWatcher;
    private IReadOnlyList<SpProLogUpdate>? _logs;
    private DateTimeOffset _logsCheckedAt = DateTimeOffset.MinValue;

    // Health bookkeeping. Guarded by _stats and never held across an await, so /health is instant.
    private readonly object _stats = new();
    private readonly PathStats _fastStats = new(), _fullStats = new();
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;
    private DateTimeOffset? _lastAttemptAt, _lastFailureAt, _lastRequestAt;
    private string? _lastError;
    private bool _lastFailureWasConnectionError;
    private int _consecutiveFailures;
    private long _linkResets, _deadlineTimeouts;

    public SpProSession(Func<CancellationToken, Task<ISpProTransport>> openTransport, string password = SpProLogin.DefaultPassword)
    {
        _openTransport = openTransport;
        _password = password;
    }

    public SpProSession(Func<Task<ISpProTransport>> openTransport, string password = SpProLogin.DefaultPassword)
        : this(_ => openTransport(), password) { }

    /// <summary>How long a reading may be reused, so a burst of requests does not re-read the inverter.</summary>
    public TimeSpan CacheFor { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How often to re-read the 85-word live block. Zero reads it whenever the snapshot cache
    /// has expired, which is the historical behaviour.
    /// <para>
    /// Setting this decouples the live block from the request rate, which matters once a fast
    /// path exists: the handful of registers a shedding decision needs can then be polled every
    /// few seconds while the rest of the live data, which moves far more slowly, is read on its
    /// own schedule rather than dragged along.
    /// </para>
    /// </summary>
    public TimeSpan LiveInterval { get; set; } = TimeSpan.Zero;

    /// <summary>Quiet period after which the serial link is closed and the port released.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How often to re-read the inverter's clock. It is a separate serial round trip and the value
    /// only matters for spotting drift, so reading it on every poll would roughly double the traffic
    /// on the link for no benefit. Between reads the last value is reused.
    /// </summary>
    public TimeSpan ClockInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How often to re-read the "Today" accumulators. They are energy totals rather than
    /// instantaneous readings, so a slow cadence loses nothing and keeps the extra round trip
    /// off the link.
    /// </summary>
    public TimeSpan TodayInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How often to sweep every display block. That is nine round trips, so it runs rarely:
    /// the blocks are mostly accumulators and configuration-shaped values that barely move.
    /// </summary>
    public TimeSpan BlockSweepInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How often to check the log write pointers. Each check is four five-word reads, so this can
    /// be frequent; records are only paged when a pointer has actually moved.
    /// </summary>
    public TimeSpan LogCheckInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Hard limit on one SP PRO round trip (request, the channel's retries, response). Zero turns it
    /// off. Keep it above the channel's own retry budget (3 × 1 s), or healthy-but-slow exchanges fail.
    /// </summary>
    public TimeSpan RoundTripDeadline { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Limit on opening the transport (TCP connect, or the serial auto-baud scan). Zero = none.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How long the session lock may be held without a single round trip completing before the
    /// supervisor breaks it. Measured from the later of the lock being taken and the last completed
    /// round trip, so a long but progressing read (a first log backfill) is never mistaken for a hang.
    /// Zero turns the supervisor off.
    /// </summary>
    public TimeSpan LockLimit { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// /health reports the session wedged when requests keep arriving on a path (fast or full) and
    /// none has been answered for this long, unless the failures are connection errors (link down).
    /// Zero turns that rule off.
    /// </summary>
    public TimeSpan StallLimit { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>How often the supervisor looks at the lock.</summary>
    public TimeSpan SupervisorPeriod { get; set; } = TimeSpan.FromSeconds(1);

    public Action<string>? Log { get; set; }

    /// <summary>True while the serial link is held open.</summary>
    public bool Connected => _client is not null;

    /// <summary>
    /// How long a fast reading may be reused. Short, because the whole point is freshness, but
    /// non-zero so several consumers asking at once do not each cost a round trip.
    /// </summary>
    public TimeSpan FastCacheFor { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Reads only the shedding-relevant words. Shares the link with everything else, so a fast
    /// poll and a block sweep cannot interleave on the wire, but it never waits for a whole slow
    /// read: a full read hands the link over between its round trips (see <see cref="ReadAsync"/>),
    /// so the wait is at most one round trip already in flight.
    /// </summary>
    public async Task<SpProFastReading?> ReadFastAsync(CancellationToken cancellationToken = default)
    {
        _lastUsed = DateTimeOffset.Now;
        NoteRequest(_fastStats);
        // A fresh enough reading needs no turn on the link at all.
        if (_fast is { } early && DateTimeOffset.Now - early.TakenAt < FastCacheFor)
        {
            NoteSuccess(_fastStats);
            return early;
        }

        var op = new LinkOperation("fast read");
        Interlocked.Increment(ref _fastWaiting);
        try { await AcquireAsync(op, cancellationToken).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _fastWaiting); }
        var attempt = new Attempt();
        try
        {
            _lastUsed = DateTimeOffset.Now;
            if (_fast is { } cached && DateTimeOffset.Now - cached.TakenAt < FastCacheFor)
            {
                NoteSuccess(_fastStats);
                return cached;
            }
            NoteAttempt();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, op.Abort.Token);
            var reading = await op.Guard(FastCoreAsync(attempt, linked.Token)).ConfigureAwait(false);
            _fast = reading;
            NoteSuccess(_fastStats);
            return reading;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            NoteFailure(_fastStats, ex, attempt.Connecting);
            Log?.Invoke($"fast read failed: {ex.Message}");
            // A broken operation's link has already been dropped by the supervisor; whatever is
            // in _client now may belong to someone else.
            if (!op.IsBroken) await CloseAsync().ConfigureAwait(false);
            return null;
        }
        finally
        {
            ReleaseOp(op);
        }
    }

    private async Task<SpProFastReading> FastCoreAsync(Attempt attempt, CancellationToken cancellationToken)
    {
        var client = await EnsureConnectedAsync(attempt, cancellationToken).ConfigureAwait(false);
        return await client.ReadFastAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Called before every register read on the session's client. During a full read, if a fast
    /// read is waiting, lends it the link and takes it back afterwards.
    /// <para>
    /// The link is one session (the SP PRO admits no second one), so the full read cannot simply
    /// run alongside; but its reads are stateless and independent, so the gap between any two of
    /// them is a safe point to let a fast read through. SemaphoreSlim hands a released slot to the
    /// longest-waiting async waiter, so the fast read (already queued) goes first and the full read
    /// queues behind it. Without this, a due block sweep (nine round trips) or an hourly log check
    /// with paging held every /fast for its whole duration.
    /// </para>
    /// </summary>
    private async Task LendLinkToFastReadsAsync(SpProClient client)
    {
        // A read abandoned by the supervisor may wake up later; it must not touch the link or the
        // lock again. Its connection is no longer the session's, which is how it finds out.
        if (!ReferenceEquals(_client, client))
            throw new ObjectDisposedException("SP PRO link", "this connection has been reset");
        if (!_fullMayYield || Volatile.Read(ref _fastWaiting) == 0 || _fullOp is not { } op) return;
        _fullMayYield = false;
        ReleaseOp(op);
        // Deliberately not cancellable: the full read's finally releases the gate, so it must hold
        // it again whatever happens. The wait is short: a fast read is a single round trip, and a
        // stuck one is broken by the supervisor. If this full read is itself abandoned meanwhile,
        // AcquireAsync gives the slot straight back and throws.
        await AcquireAsync(op, CancellationToken.None).ConfigureAwait(false);
        _fullMayYield = true;
        // A failed fast read drops the link; carrying on would read through a disposed client.
        if (!ReferenceEquals(_client, client))
            throw new IOException("the SP PRO link was reset while a fast read had it");
    }

    /// <summary>Reads live data, connecting first if necessary. Never throws; failures land in the snapshot.</summary>
    public async Task<SpProSnapshot> ReadAsync(CancellationToken cancellationToken = default)
    {
        NoteRequest(_fullStats);
        // Full reads queue behind each other here rather than on the link, so the link can be lent
        // to fast reads mid-way without a second full read slipping in and repeating the work.
        await _fullGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _lastUsed = DateTimeOffset.Now;
            if (_cached is { } c && DateTimeOffset.Now - c.TakenAt < CacheFor)
            {
                if (c.Healthy) NoteSuccess(_fullStats);
                return c;
            }

            // Cached, but a refresh runs a process; it never throws, so it is safe to have in hand
            // for the error path too. Read before taking the lock, which it has no business holding.
            var host = _hostClock.Read();
            var op = new LinkOperation("full read");
            await AcquireAsync(op, cancellationToken).ConfigureAwait(false);
            var attempt = new Attempt();
            try
            {
                _fullOp = op;
                _fullMayYield = true;
                NoteAttempt();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, op.Abort.Token);
                var snapshot = await op.Guard(ReadFullAsync(op, attempt, host, linked.Token, cancellationToken))
                                       .ConfigureAwait(false);
                if (snapshot.Healthy) NoteSuccess(_fullStats);
                return snapshot;
            }
            catch (Exception ex) when (op.IsBroken && !cancellationToken.IsCancellationRequested)
            {
                // The supervisor broke this read: the link is already gone and the lock released.
                NoteFailure(_fullStats, ex, attempt.Connecting);
                Log?.Invoke($"sp pro read failed: {ex.Message}");
                return _cached = Failed(ex, host);
            }
            finally
            {
                _fullMayYield = false;
                _fullOp = null;
                ReleaseOp(op);
            }
        }
        finally
        {
            _fullGate.Release();
        }
    }

    /// <summary>The body of <see cref="ReadAsync"/>; runs holding both gates.</summary>
    private async Task<SpProSnapshot> ReadFullAsync(LinkOperation op, Attempt attempt, HostClockStatus host,
                                                    CancellationToken cancellationToken, CancellationToken callerToken)
    {
        SpProClient? client = null;

        try
        {
            client = await EnsureConnectedAsync(attempt, cancellationToken).ConfigureAwait(false);
            if (_live is null || LiveInterval <= TimeSpan.Zero
                || DateTimeOffset.Now - _liveReadAt >= LiveInterval)
            {
                _live = await client.ReadLiveAsync(cancellationToken).ConfigureAwait(false);
                _liveReadAt = DateTimeOffset.Now;
            }
            var live = _live;
            var unit = await client.ReadUnitInfoAsync(cancellationToken).ConfigureAwait(false);

            if (_clock is null || DateTimeOffset.Now - _clockReadAt >= ClockInterval)
            {
                _clock = (await client.ReadClockAsync(cancellationToken).ConfigureAwait(false)).Time;
                _clockReadAt = DateTimeOffset.Now;
                // Drift is only meaningful at the instant it was measured, so capture it here
                // rather than letting a consumer compare a stale timestamp against "now".
                // DateTime.Now is this host's clock, which is why the measurement is only
                // reported while that clock is known to be disciplined.
                _clockDriftSeconds = Drift(host, SpProScaling.Round((_clock.Value - DateTime.Now).TotalSeconds, 1));
            }

            if (_today is null || DateTimeOffset.Now - _todayReadAt >= TodayInterval)
            {
                _today = await client.ReadTodayAsync(cancellationToken).ConfigureAwait(false);
                _todayReadAt = DateTimeOffset.Now;
            }

            if (_blocks is null || DateTimeOffset.Now - _blocksReadAt >= BlockSweepInterval)
            {
                _blocks = await client.ReadAllBlocksAsync(cancellationToken).ConfigureAwait(false);
                _blocksReadAt = DateTimeOffset.Now;
            }

            if (_logs is null || DateTimeOffset.Now - _logsCheckedAt >= LogCheckInterval)
            {
                // The watcher outlives connections (it remembers which records it has already
                // captured), so point it at the current one. Holding on to the first client meant
                // that after any reconnect every log check hit a disposed stream, failed the whole
                // read, dropped the link, and did the same again on the next request: a loop that
                // starved every consumer of the full snapshot until the process restarted.
                _logWatcher ??= new SpProLogWatcher(client) { Log = Log };
                _logWatcher.Client = client;
                var updates = await _logWatcher.PollAsync(cancellationToken).ConfigureAwait(false);
                // Carry forward the last records seen for each log, so a consumer polling
                // faster than the check interval still sees them rather than an empty list.
                _logs = Merge(_logs, updates);
                _logsCheckedAt = DateTimeOffset.Now;
            }

            // Re-check at probe cadence rather than clock-read cadence, so losing NTP takes the
            // figure away within the minute instead of up to ClockInterval later.
            return _cached = new SpProSnapshot(DateTimeOffset.Now, live, _clock, null, unit,
                                               Drift(host, _clockDriftSeconds), _clockReadAt, host,
                                               _today, _todayReadAt, _blocks, _blocksReadAt,
                                               _logs, _logsCheckedAt, _liveReadAt);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Abandoned by the supervisor: the caller has already moved on and reported it. Touch
            // nothing; the session state belongs to whoever holds the lock now.
            if (op.IsBroken) throw;
            // Drop the link so the next request reconnects cleanly rather than reusing a broken one,
            // but only if it is still the one this read used: while the link was lent out, a fast
            // read may already have dropped it and another opened a fresh one.
            NoteFailure(_fullStats, ex, attempt.Connecting);
            Log?.Invoke($"sp pro read failed: {ex.Message}");
            if (client is null || ReferenceEquals(_client, client)) await CloseAsync().ConfigureAwait(false);
            return _cached = Failed(ex, host);
        }
    }

    /// <summary>A failed snapshot: the error, with the last good figures carried along.</summary>
    private SpProSnapshot Failed(Exception ex, HostClockStatus host) =>
        new(DateTimeOffset.Now, _cached?.Live, _cached?.InverterClock,
            ex.Message, _cached?.Unit, Drift(host, _cached?.ClockDriftSeconds),
            _cached?.ClockReadAt, host, _cached?.Today, _cached?.TodayReadAt,
            _cached?.Blocks, _cached?.BlocksReadAt,
            _cached?.Logs, _cached?.LogsCheckedAt, _liveReadAt);

    /// <summary>
    /// Keeps the most recent non-empty record list for each log. A poll that found nothing new
    /// reports zero records, which is correct for that poll but would otherwise erase what the
    /// previous one found before a consumer had seen it.
    /// </summary>
    private static IReadOnlyList<SpProLogUpdate> Merge(
        IReadOnlyList<SpProLogUpdate>? previous, IReadOnlyList<SpProLogUpdate> latest)
    {
        if (previous is null) return latest;
        var carried = previous.ToDictionary(u => u.Type);
        return [.. latest.Select(u => u.Count > 0 || !carried.TryGetValue(u.Type, out var old)
                                      ? u
                                      : u with { Records = old.Records, CapturedAt = old.CapturedAt })];
    }

    /// <summary>
    /// Withholds a drift figure whose reference we know to be unsound. A drift is the difference
    /// between the inverter's clock and this host's, so an undisciplined host clock makes the
    /// number meaningless — and a meaningless number that still looks like a measurement is worse
    /// than no number at all. An <em>unverifiable</em> host clock (anywhere we cannot interrogate
    /// the OS) is not the same as a bad one, so the figure stands.
    /// </summary>
    internal static double? Drift(HostClockStatus host, double? measured) =>
        host.Synchronized == false ? null : measured;

    /// <summary>
    /// Reads an arbitrary register block through the live session.
    /// <para>
    /// The SP PRO admits one session at a time, so without this the only way to look at a block the
    /// bridge does not decode was to stop the service and take the port with a separate process.
    /// Doing that repeatedly wedged the USB device hard enough to need a device-level reset, so
    /// exploration goes through the gate like everything else. Read-only by construction: there is
    /// no write counterpart.
    /// </para>
    /// </summary>
    public async Task<ushort[]> ReadWordsAsync(uint address, int wordCount, CancellationToken cancellationToken = default)
    {
        var op = new LinkOperation("raw read");
        await AcquireAsync(op, cancellationToken).ConfigureAwait(false);
        try
        {
            _lastUsed = DateTimeOffset.Now;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, op.Abort.Token);
            return await op.Guard(RawCoreAsync(address, wordCount, linked.Token)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Log?.Invoke($"raw read of {address} failed: {ex.Message}");
            if (!op.IsBroken) await CloseAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            ReleaseOp(op);
        }
    }

    private async Task<ushort[]> RawCoreAsync(uint address, int wordCount, CancellationToken cancellationToken)
    {
        var client = await EnsureConnectedAsync(new Attempt(), cancellationToken).ConfigureAwait(false);
        return await client.ReadWordsAsync(address, wordCount, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Closes the link once it has been idle, freeing the port. Run for the lifetime of the host.</summary>
    public async Task RunIdleReaperAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            if (!Connected || DateTimeOffset.Now - _lastUsed < IdleTimeout) continue;

            var op = new LinkOperation("idle release");
            try { await AcquireAsync(op, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            try
            {
                if (Connected && DateTimeOffset.Now - _lastUsed >= IdleTimeout)
                {
                    Log?.Invoke($"idle for {IdleTimeout.TotalSeconds:0}s — releasing the SP PRO port");
                    await op.Guard(CloseAsync()).ConfigureAwait(false);
                }
            }
            catch (SpProLinkResetException) { }
            finally { ReleaseOp(op); }
        }
        await CloseAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Watches the session lock and breaks it when it is stuck. Run for the lifetime of the host.
    /// <para>
    /// Two triggers: a round trip still on the wire well past <see cref="RoundTripDeadline"/> (the
    /// client's own deadline should have ended it; this is the backstop), or the lock held for
    /// <see cref="LockLimit"/> with no round trip completing. Either way it logs, closes the
    /// connection, fails the holder and releases the lock, so the next request reconnects.
    /// </para>
    /// </summary>
    public async Task RunSupervisorAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try { await Task.Delay(SupervisorPeriod, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            try { CheckLink(DateTimeOffset.Now); }
            catch (Exception ex) { Log?.Invoke($"link supervisor: {ex.Message}"); }
        }
    }

    private void CheckLink(DateTimeOffset now)
    {
        if (LockLimit <= TimeSpan.Zero) return;
        var lease = _lease;
        if (lease is null || lease.IsReleased) return;

        var client = _client ?? _handshaking;
        string? why = null;
        if (RoundTripDeadline > TimeSpan.Zero && client?.InFlightSince is { } since
            && now - since > RoundTripDeadline + TimeSpan.FromSeconds(1))
        {
            why = $"a round trip has been on the wire for {(now - since).TotalSeconds:0.#} s, "
                  + $"past its {RoundTripDeadline.TotalSeconds:0.#} s deadline";
        }
        else if (now - Progress(lease, client) > LockLimit)
        {
            why = $"the {lease.Op.Name} has held the session lock for {(now - lease.Since).TotalSeconds:0.#} s "
                  + $"with no round trip completing for {(now - Progress(lease, client)).TotalSeconds:0.#} s "
                  + $"(limit {LockLimit.TotalSeconds:0.#} s)";
        }
        if (why is null) return;

        Log?.Invoke($"SP PRO LINK STUCK: {why}. Closing the connection and releasing the lock; "
                    + "the next request reconnects.");
        Break(lease.Op, $"SP PRO link reset by the supervisor: {why}");
    }

    private static DateTimeOffset Progress(Lease lease, SpProClient? client) =>
        client?.LastRoundTripAt is { } last && last > lease.Since ? last : lease.Since;

    /// <summary>Fails <paramref name="op"/>, closes the connection under it and releases its lock.</summary>
    private void Break(LinkOperation op, string why)
    {
        Lease? current;
        lock (op)
        {
            if (op.IsBroken) return;
            op.Broken.TrySetException(new SpProLinkResetException(why));
            current = op.Current;
        }
        Interlocked.Increment(ref _linkResets);
        // Close the socket first: whatever the holder is stuck in then fails, and no new connection
        // can be opened until this one is gone (EnsureConnectedAsync waits for the teardown).
        DropLink();
        if (current is not null) Release(current);
        // Off this thread: cancellation runs callbacks inline, and they belong to the stuck caller.
        _ = Task.Run(() => { try { op.Abort.Cancel(); } catch (Exception) { } });
    }

    /// <summary>Takes the connection away without the courtesy goodbye (the link is presumed dead).</summary>
    private void DropLink()
    {
        var client = Interlocked.Exchange(ref _client, null);
        var handshaking = Interlocked.Exchange(ref _handshaking, null);
        if (client is null && handshaking is null) return;
        AddTeardown(Task.Run(async () =>
        {
            foreach (var c in new[] { client, handshaking })
                if (c is not null)
                    try { await c.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }));
    }

    private void AddTeardown(Task task)
    {
        lock (_teardownLock)
            _teardown = _teardown.IsCompleted ? task : Task.WhenAll(_teardown, task);
    }

    /// <summary>
    /// The SP PRO admits one session, so never open a connection while an old one may still be
    /// alive: wait (bounded) for any connection being torn down, or refuse.
    /// </summary>
    private async Task WaitForTeardownAsync(CancellationToken cancellationToken)
    {
        Task teardown;
        lock (_teardownLock) teardown = _teardown;
        if (teardown.IsCompleted) return;
        var limit = ConnectTimeout > TimeSpan.Zero ? ConnectTimeout : TimeSpan.FromSeconds(20);
        if (await Task.WhenAny(teardown, Task.Delay(limit, cancellationToken)).ConfigureAwait(false) != teardown)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new SpProException("the previous SP PRO connection has not closed yet; not opening a second session");
        }
    }

    private async Task<SpProClient> EnsureConnectedAsync(Attempt attempt, CancellationToken cancellationToken)
    {
        if (_client is { } existing) return existing;
        attempt.Connecting = true;
        await WaitForTeardownAsync(cancellationToken).ConfigureAwait(false);
        Log?.Invoke("connecting to the SP PRO ...");

        ISpProTransport transport;
        using (var open = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            if (ConnectTimeout > TimeSpan.Zero) open.CancelAfter(ConnectTimeout);
            var gaveUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = open.Token.Register(() => gaveUp.TrySetResult());
            var opening = _openTransport(open.Token);
            if (await Task.WhenAny(opening, gaveUp.Task).ConfigureAwait(false) != opening)
            {
                // The open ignored cancellation. If it ever succeeds, close what it opened before
                // anyone may connect again.
                AddTeardown(DisposeWhenOpenedAsync(opening));
                cancellationToken.ThrowIfCancellationRequested();
                throw new SpProDeadlineException($"opening the SP PRO link took longer than {ConnectTimeout.TotalSeconds:0.#} s");
            }
            try
            {
                transport = await opening.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new SpProDeadlineException($"opening the SP PRO link took longer than {ConnectTimeout.TotalSeconds:0.#} s");
            }
        }

        SpProClient? client = null;
        client = new SpProClient(transport) // read-only
        {
            BeforeRead = () => LendLinkToFastReadsAsync(client!),
            RoundTripDeadline = RoundTripDeadline,
        };
        _handshaking = client;
        try
        {
            var info = await client.ConnectAsync(_password, cancellationToken).ConfigureAwait(false);
            // The supervisor may have taken the connection away while it was logging in.
            if (Interlocked.CompareExchange(ref _handshaking, null, client) != client)
                throw new SpProLinkResetException("the SP PRO link was reset during login");
            Log?.Invoke($"connected: link port {info.LinkPort}, {(info.LoggedIn ? "login accepted" : "no login required")}");
            _client = client;
            attempt.Connecting = false;
            return client;
        }
        catch
        {
            Interlocked.CompareExchange(ref _handshaking, null, client);
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task DisposeWhenOpenedAsync(Task<ISpProTransport> opening)
    {
        try { await (await opening.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { }
    }

    private async Task CloseAsync()
    {
        var client = Interlocked.Exchange(ref _client, null);
        if (client is null) return;
        // The goodbye is a round trip under the deadline, and is skipped outright once the
        // connection has missed one, so closing a dead link costs nothing.
        try { await client.DisconnectAsync().ConfigureAwait(false); } catch (Exception) { }
        try { await client.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
    }

    // ---- the session lock ----

    private async Task AcquireAsync(LinkOperation op, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var lease = new Lease(op);
        lock (op)
        {
            if (op.IsBroken)
            {
                // Abandoned while it waited (a full read lending the link): hand the slot straight on.
                lease.MarkReleased();
                _gate.Release();
                throw new SpProLinkResetException("the read was abandoned while it waited for the link");
            }
            op.Current = lease;
        }
        _lease = lease;
    }

    private void ReleaseOp(LinkOperation op)
    {
        Lease? current;
        lock (op) current = op.Current;
        if (current is not null) Release(current);
    }

    /// <summary>Releases the gate for this lease exactly once, whoever gets there first: its holder or the supervisor.</summary>
    private void Release(Lease lease)
    {
        if (!lease.MarkReleased()) return;
        Interlocked.CompareExchange(ref _lease, null, lease);
        _gate.Release();
    }

    /// <summary>One caller's use of the link. A full read keeps one across the times it lends the link out.</summary>
    private sealed class LinkOperation(string name)
    {
        public string Name { get; } = name;
        public CancellationTokenSource Abort { get; } = new();
        public TaskCompletionSource Broken { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsBroken => Broken.Task.IsCompleted;
        /// <summary>The lease it holds now, or last held. Guarded by locking the operation.</summary>
        public Lease? Current { get; set; }

        /// <summary>
        /// Awaits <paramref name="work"/>, unless the supervisor breaks this operation first; then
        /// throws at once, leaving the stuck work behind (its connection is already closed).
        /// </summary>
        public async Task<T> Guard<T>(Task<T> work)
        {
            if (!work.IsCompleted && await Task.WhenAny(work, Broken.Task).ConfigureAwait(false) != work)
            {
                Observe(work);
                await Broken.Task.ConfigureAwait(false);
            }
            return await work.ConfigureAwait(false);
        }

        public async Task Guard(Task work)
        {
            if (!work.IsCompleted && await Task.WhenAny(work, Broken.Task).ConfigureAwait(false) != work)
            {
                Observe(work);
                await Broken.Task.ConfigureAwait(false);
            }
            await work.ConfigureAwait(false);
        }

        private static void Observe(Task task) =>
            task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                              TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                              TaskScheduler.Default);
    }

    /// <summary>One acquisition of the session lock.</summary>
    private sealed class Lease(LinkOperation op)
    {
        private int _released;
        public LinkOperation Op { get; } = op;
        public DateTimeOffset Since { get; } = DateTimeOffset.Now;
        public bool IsReleased => Volatile.Read(ref _released) != 0;
        /// <summary>True for whoever releases it first.</summary>
        public bool MarkReleased() => Interlocked.Exchange(ref _released, 1) == 0;
    }

    /// <summary>Whether a failure happened while connecting (link down) rather than reading.</summary>
    private sealed class Attempt
    {
        public volatile bool Connecting;
    }

    // ---- health ----

    private sealed class PathStats
    {
        public DateTimeOffset? LastRequest, LastSuccess, LastFailure, UnansweredSince;
        public int RequestsUnanswered;
        public bool LastFailureWasConnectionError;
    }

    private TimeSpan QuietGap => StallLimit > TimeSpan.Zero ? StallLimit : TimeSpan.FromMinutes(3);

    private void NoteRequest(PathStats path)
    {
        var now = DateTimeOffset.Now;
        lock (_stats)
        {
            // After a quiet spell the clock starts again: an idle bridge is not a stuck one.
            if (path.LastRequest is { } last && now - last > QuietGap) path.UnansweredSince = null;
            if (path.UnansweredSince is null)
            {
                path.UnansweredSince = now;
                path.RequestsUnanswered = 0;
            }
            path.RequestsUnanswered++;
            path.LastRequest = now;
            _lastRequestAt = now;
        }
    }

    private void NoteAttempt()
    {
        lock (_stats) _lastAttemptAt = DateTimeOffset.Now;
    }

    private void NoteSuccess(PathStats path)
    {
        var now = DateTimeOffset.Now;
        lock (_stats)
        {
            path.LastSuccess = now;
            path.UnansweredSince = null;
            path.RequestsUnanswered = 0;
            _consecutiveFailures = 0;
        }
    }

    /// <summary>
    /// A failure that says the link is down rather than splink being stuck: anything while
    /// connecting, or a socket/stream error or a closed connection mid-read. Not a disposed
    /// object, a protocol mismatch or a lock reset: those can be splink's own fault.
    /// </summary>
    private static bool IsConnectionError(Exception ex, bool duringConnect)
    {
        if (duringConnect) return true;
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is IOException or System.Net.Sockets.SocketException
                || (e is SpProProtocolException && e.Message.Contains("connection was closed", StringComparison.Ordinal)))
                return true;
        return false;
    }

    private void NoteFailure(PathStats path, Exception ex, bool duringConnect)
    {
        duringConnect = IsConnectionError(ex, duringConnect);
        var now = DateTimeOffset.Now;
        lock (_stats)
        {
            path.LastFailure = now;
            path.LastFailureWasConnectionError = duringConnect;
            _lastFailureAt = now;
            _lastError = ex.Message;
            _lastFailureWasConnectionError = duringConnect;
            _consecutiveFailures++;
            if (ex is SpProDeadlineException) _deadlineTimeouts++;
        }
    }

    /// <summary>The session's health from memory alone: never waits, never touches the link.</summary>
    public SpProHealth GetHealth()
    {
        var now = DateTimeOffset.Now;
        var lease = _lease;
        if (lease is { IsReleased: true }) lease = null;
        var client = _client ?? _handshaking;
        double? held = lease is null ? null : Round((now - lease.Since).TotalSeconds);
        double? stalled = lease is null ? null : Round((now - Progress(lease, client)).TotalSeconds);

        lock (_stats)
        {
            string? reason = null;
            // The supervisor breaks a stuck lock at LockLimit; 5 s later (less for tiny limits) it should be gone.
            // Still held then means the supervisor could not free it, which only a restart fixes.
            var grace = LockLimit < TimeSpan.FromSeconds(5) ? LockLimit : TimeSpan.FromSeconds(5);
            if (LockLimit > TimeSpan.Zero && stalled > (LockLimit + grace).TotalSeconds)
                reason = $"the {lease!.Op.Name} has held the SP PRO lock for {held} s without progress";
            reason ??= Stalled("fast", _fastStats, now) ?? Stalled("full", _fullStats, now);

            var arriving = _lastRequestAt is { } r && now - r <= QuietGap;
            var status = reason is not null ? "wedged" : _consecutiveFailures > 0 ? "degraded" : "ok";
            return new SpProHealth(
                status, reason is not null, reason ?? (_consecutiveFailures > 0 ? _lastError : null), Connected,
                _startedAt, Max(_fastStats.LastSuccess, _fullStats.LastSuccess),
                _fastStats.LastSuccess, _fullStats.LastSuccess,
                _lastAttemptAt, _lastFailureAt, _lastError, _lastFailureWasConnectionError, _consecutiveFailures,
                _lastRequestAt, arriving,
                Unanswered(_fastStats, now), Unanswered(_fullStats, now),
                lease?.Op.Name, held, stalled,
                Interlocked.Read(ref _linkResets), _deadlineTimeouts,
                RoundTripDeadline.TotalSeconds, LockLimit.TotalSeconds, StallLimit.TotalSeconds);
        }
    }

    /// <summary>
    /// Requests keep arriving on this path and none has been answered for StallLimit, and the
    /// failures (if any) are not connection errors. Caller holds _stats.
    /// </summary>
    private string? Stalled(string name, PathStats path, DateTimeOffset now)
    {
        if (StallLimit <= TimeSpan.Zero || path.UnansweredSince is not { } since) return null;
        if (now - since <= StallLimit) return null;
        var arriving = path.LastRequest is { } last && now - last <= StallLimit && path.RequestsUnanswered >= 2;
        if (!arriving) return null;
        // Link down: attempts keep completing, quickly, as connection failures. A restart cannot help.
        var linkDown = path.LastFailure is { } failed && path.LastFailureWasConnectionError
                       && failed >= since && now - failed <= StallLimit;
        if (linkDown) return null;
        return $"{path.RequestsUnanswered} {name} read request(s) in {Round((now - since).TotalSeconds)} s "
               + "and none answered" + (path.LastFailure is { } f && f >= since ? $"; last error: {_lastError}" : "");
    }

    private static double? Unanswered(PathStats path, DateTimeOffset now) =>
        path.UnansweredSince is { } since ? Round((now - since).TotalSeconds) : null;

    private static DateTimeOffset? Max(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a > b ? a : b;

    private static double Round(double seconds) => Math.Round(seconds, 1);

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        _gate.Dispose();
        _fullGate.Dispose();
    }
}
