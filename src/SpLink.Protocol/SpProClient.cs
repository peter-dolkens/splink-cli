using System.Buffers.Binary;
using SpLink.Protocol.Transport;

namespace SpLink.Protocol;

public sealed record SpProConnectionInfo(int LinkPort, int BaudCode, string BaudDescription, bool LoggedIn);

public sealed record SpProClockReading(DateTime Time, DayOfWeek StoredDayOfWeek, ushort[] RawWords)
{
    /// <summary>True when the separately stored weekday agrees with the calendar date.</summary>
    public bool DayOfWeekConsistent => StoredDayOfWeek == Time.DayOfWeek;
}

/// <summary>
/// High-level SP PRO session: connect/login as SP LINK does, then read live data and the real-time clock.
/// <para>
/// Read-only by default. Because this talks to live power equipment, every write is refused unless the caller
/// opts in with <c>allowWrites</c>. The only exceptions are the connection-lifecycle registers (the login
/// challenge response and the disconnect notification), which are volatile protocol state, not device settings.
/// </para>
/// </summary>
public sealed class SpProClient(ISpProTransport transport, bool allowWrites = false) : IAsyncDisposable
{
    private int _linkPort = -1;
    private SpProScaleFactors? _scaleFactors;
    private int? _memoryMapVersion;
    private SpProUnitInfo? _unitInfo;
    private SpProLogReader? _logs;

    public ISpProTransport Transport { get; } = transport;
    public FrameChannel Channel { get; } = new(transport);

    /// <summary>When false (the default) any write outside the connection handshake throws <see cref="SpProReadOnlyException"/>.</summary>
    public bool AllowWrites { get; } = allowWrites;

    /// <summary>Set false to skip the courtesy "SP LINK disconnecting" write on <see cref="DisconnectAsync"/>.</summary>
    public bool NotifyOnDisconnect { get; set; } = true;
    public SpProConnectionInfo? Connection { get; private set; }

    public Action<string>? Trace
    {
        get => Channel.Trace;
        set => Channel.Trace = value;
    }

    /// <summary>
    /// Reproduces SP LINK's connection sequence: detect the unit via the link-port register, run the MD5
    /// challenge/response login if the unit asks for it, then confirm the port and its configured speed.
    /// </summary>
    public async Task<SpProConnectionInfo> ConnectAsync(string password = SpProLogin.DefaultPassword, CancellationToken cancellationToken = default)
    {
        var portResponse = await ExchangeAsync(SpProFrame.BuildRead(SpProRegisters.LinkPort, 1), cancellationToken).ConfigureAwait(false);
        if (portResponse[2] == 0x5A && portResponse[3] == 0x5A && portResponse[4] == 0x5A && portResponse[5] == 0x5A)
            throw new SpProMultiPhaseBlockedException("Connection refused: in a Powerchain system connect to the L1 System Manager SP PRO");

        int port = BinaryPrimitives.ReadUInt16LittleEndian(portResponse.AsSpan(SpProFrame.HeaderLength, 2));
        bool loggedIn = false;

        if (port == 0xFFFF)
        {
            var challengeResponse = await ExchangeAsync(SpProFrame.BuildRead(SpProRegisters.LoginChallenge, 8), cancellationToken).ConfigureAwait(false);
            var challenge = challengeResponse.AsSpan(SpProFrame.HeaderLength, SpProLogin.ChallengeLength);
            var answer = SpProLogin.ComputeResponseWords(challenge, password);

            await ExchangeAsync(SpProFrame.BuildWrite(SpProRegisters.LoginChallenge, answer), cancellationToken).ConfigureAwait(false);

            var result = await ExchangeAsync(SpProFrame.BuildRead(SpProRegisters.LoginResult, 1), cancellationToken).ConfigureAwait(false);
            if (result[SpProFrame.HeaderLength] != 1)
                throw new SpProLoginException("SP PRO login failed: incorrect password");
            loggedIn = true;

            portResponse = await ExchangeAsync(SpProFrame.BuildRead(SpProRegisters.LinkPort, 1), cancellationToken).ConfigureAwait(false);
            port = BinaryPrimitives.ReadUInt16LittleEndian(portResponse.AsSpan(SpProFrame.HeaderLength, 2));
        }

        uint baudRegister = port switch
        {
            1 => SpProRegisters.Port1BaudCode,
            2 => SpProRegisters.Port2BaudCode,
            _ => throw new SpProProtocolException($"Unexpected SP PRO link port {port} (expected 1 or 2)"),
        };
        var baudResponse = await ExchangeAsync(SpProFrame.BuildRead(baudRegister, 1), cancellationToken).ConfigureAwait(false);
        int baudCode = baudResponse[SpProFrame.HeaderLength];
        var baudDescription = SpProRegisters.BaudCodeToString(baudCode);
        if (baudDescription is "Auto" or "Error")
            throw new SpProProtocolException($"SP PRO reported an unusable port speed code {baudCode}");

        _linkPort = port;
        Connection = new SpProConnectionInfo(port, baudCode, baudDescription, loggedIn);
        return Connection;
    }

    /// <summary>
    /// A hard limit on one round trip (request, retries and response), or zero for none. Enforced
    /// even when the transport ignores cancellation: the caller gets <see cref="SpProDeadlineException"/>
    /// when it passes, the stuck exchange is abandoned, and the connection is marked
    /// <see cref="TimedOut"/> so nothing else is read through it. The owner then drops it.
    /// </summary>
    public TimeSpan RoundTripDeadline { get; set; } = TimeSpan.Zero;

    /// <summary>True once a round trip has missed <see cref="RoundTripDeadline"/>; every later one fails at once.</summary>
    public bool TimedOut => Volatile.Read(ref _timedOut);
    private bool _timedOut;

    private long _inFlightSinceTicks;
    private long _lastRoundTripTicks;

    /// <summary>When the round trip now on the wire started, or null when none is.</summary>
    public DateTimeOffset? InFlightSince =>
        Interlocked.Read(ref _inFlightSinceTicks) is var t and not 0 ? new DateTimeOffset(t, TimeSpan.Zero) : null;

    /// <summary>When the last round trip on this connection completed, or null before the first.</summary>
    public DateTimeOffset? LastRoundTripAt =>
        Interlocked.Read(ref _lastRoundTripTicks) is var t and not 0 ? new DateTimeOffset(t, TimeSpan.Zero) : null;

    /// <summary>One request/response exchange, under <see cref="RoundTripDeadline"/> when one is set.</summary>
    private async Task<byte[]> ExchangeAsync(byte[] request, CancellationToken cancellationToken)
    {
        if (TimedOut)
            throw new SpProDeadlineException("an earlier round trip on this connection missed its deadline; reconnect");
        Interlocked.Exchange(ref _inFlightSinceTicks, DateTimeOffset.UtcNow.UtcTicks);
        try
        {
            var response = RoundTripDeadline > TimeSpan.Zero
                ? await ExchangeWithinDeadlineAsync(request, RoundTripDeadline, cancellationToken).ConfigureAwait(false)
                : await Channel.ExchangeAsync(request, cancellationToken).ConfigureAwait(false);
            Interlocked.Exchange(ref _lastRoundTripTicks, DateTimeOffset.UtcNow.UtcTicks);
            return response;
        }
        finally
        {
            Interlocked.Exchange(ref _inFlightSinceTicks, 0);
        }
    }

    private async Task<byte[]> ExchangeWithinDeadlineAsync(byte[] request, TimeSpan limit, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limit);
        var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (deadline.Token.Register(() => expired.TrySetResult()))
        {
            var exchange = Channel.ExchangeAsync(request, deadline.Token);
            if (await Task.WhenAny(exchange, expired.Task).ConfigureAwait(false) == exchange)
            {
                try { return await exchange.ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            }
            else
            {
                // The transport ignored the cancellation. Leave the exchange behind (the owner
                // disposes the transport, which ends it) and make sure its fault is observed.
                _ = exchange.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                                          TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                                          TaskScheduler.Default);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        Volatile.Write(ref _timedOut, true);
        throw new SpProDeadlineException(
            $"no complete answer from the SP PRO within {limit.TotalSeconds:0.#} s (round-trip deadline)");
    }

    /// <summary>
    /// Awaited before every register read. A session uses it to hand the link to a more urgent
    /// reader between round trips of a long sequence (a block sweep, log paging): reads are
    /// stateless, so any gap between two of them is a safe place to let another one in.
    /// </summary>
    public Func<Task>? BeforeRead { get; set; }

    public async Task<ushort[]> ReadWordsAsync(uint address, int wordCount, CancellationToken cancellationToken = default)
    {
        if (BeforeRead is { } beforeRead) await beforeRead().ConfigureAwait(false);
        var response = await ExchangeAsync(SpProFrame.BuildRead(address, wordCount), cancellationToken).ConfigureAwait(false);
        return SpProFrame.DataWords(response);
    }

    public async Task WriteWordsAsync(uint address, ReadOnlyMemory<ushort> words, CancellationToken cancellationToken = default)
    {
        if (!AllowWrites && !SpProRegisters.IsConnectionLifecycleRegister(address))
            throw new SpProReadOnlyException(
                $"Refusing to write to register 0x{address:X} ({address}): this client is read-only. "
                + "Construct SpProClient with allowWrites: true to permit writes to the inverter.");

        var request = SpProFrame.BuildWrite(address, words.Span);
        var response = await ExchangeAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.AsSpan().SequenceEqual(request))
            throw new SpProProtocolException($"SP PRO did not echo the write to 0x{address:X}");
    }

    /// <summary>Reads the model-specific analogue scaling constants, caching them for the session.</summary>
    public async Task<SpProScaleFactors> ReadScaleFactorsAsync(CancellationToken cancellationToken = default)
    {
        if (_scaleFactors is not null) return _scaleFactors;
        var words = await ReadWordsAsync(SpProRegisters.CommonScaleFactors, 6, cancellationToken).ConfigureAwait(false);
        return _scaleFactors = SpProScaleFactors.FromWords(words);
    }

    /// <summary>Reads and decodes the live "Now" data: SoC, battery, AC load, charger and generator state.</summary>
    public async Task<SpProLiveReading> ReadLiveAsync(CancellationToken cancellationToken = default)
    {
        var scale = await ReadScaleFactorsAsync(cancellationToken).ConfigureAwait(false);
        var words = await ReadWordsAsync(SpProRegisters.NowBlock, SpProRegisters.NowBlockWordCount, cancellationToken).ConfigureAwait(false);
        return SpProLiveData.Decode(words, scale);
    }

    /// <summary>
    /// Reads the memory-map version, cached for the session. Several blocks moved fields between
    /// versions, so decoders are told the version rather than assuming the newest layout.
    /// </summary>
    public async Task<int> ReadMemoryMapVersionAsync(CancellationToken cancellationToken = default)
    {
        if (_memoryMapVersion is { } cached) return cached;
        var words = await ReadWordsAsync(SpProRegisters.ConfigStatus, SpProRegisters.ConfigStatusWordCount,
                                         cancellationToken).ConfigureAwait(false);
        return (_memoryMapVersion = words[SpProRegisters.MemoryMapVersionOffset]).Value;
    }

    /// <summary>Reads and decodes the "Today" accumulators: energy in and out, run hours, AC-coupled totals.</summary>
    public async Task<SpProTodayReading> ReadTodayAsync(CancellationToken cancellationToken = default)
    {
        var scale = await ReadScaleFactorsAsync(cancellationToken).ConfigureAwait(false);
        var version = await ReadMemoryMapVersionAsync(cancellationToken).ConfigureAwait(false);
        var words = await ReadWordsAsync(SpProRegisters.TodayBlock, SpProRegisters.TodayBlockWordCount,
                                         cancellationToken).ConfigureAwait(false);
        return SpProTodayData.Decode(words, scale, version);
    }

    /// <summary>
    /// Reads and decodes every register block SP LINK displays. One round trip per block, so this
    /// is for a slow cadence rather than live polling.
    /// </summary>
    public async Task<IReadOnlyList<SpProBlockReading>> ReadAllBlocksAsync(CancellationToken cancellationToken = default)
    {
        var scale = await ReadScaleFactorsAsync(cancellationToken).ConfigureAwait(false);
        var readings = new List<SpProBlockReading>(SpProDisplayBlocks.All.Length);
        foreach (var block in SpProDisplayBlocks.All)
        {
            ushort[] words;
            try
            {
                words = await ReadWordsAsync(block.Address, block.WordCount, cancellationToken).ConfigureAwait(false);
            }
            catch (SpProException ex) when (ex is not SpProDeadlineException)
            {
                // A block the unit does not implement must not take the whole sweep down. A missed
                // deadline is different: the link is gone, and the sweep must fail with it.
                continue;
            }
            readings.Add(SpProDisplayDecoder.Decode(block, words, scale));
        }
        return readings;
    }

    /// <summary>
    /// Reads only the words a shedding decision needs: one 46-word round trip rather than the
    /// whole 85-word block, so the same reading can be taken every second at a fraction of the
    /// register load.
    /// </summary>
    public async Task<SpProFastReading> ReadFastAsync(CancellationToken cancellationToken = default)
    {
        var scale = await ReadScaleFactorsAsync(cancellationToken).ConfigureAwait(false);
        var words = new Dictionary<int, ushort>();
        foreach (var (offset, count) in SpProRegisters.FastWindows)
        {
            var read = await ReadWordsAsync(SpProRegisters.NowBlock + (uint)offset, count,
                                            cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < read.Length; i++)
                words[offset + i] = read[i];
        }
        return SpProFastData.Decode(words, scale);
    }

    /// <summary>Access to the logged performance data (read-only).</summary>
    public SpProLogReader Logs => _logs ??= new SpProLogReader(this);

    /// <summary>Reads the inverter's model, serial number and hardware revision.</summary>
    public async Task<SpProUnitInfo> ReadUnitInfoAsync(CancellationToken cancellationToken = default)
    {
        if (_unitInfo is not null) return _unitInfo;
        var words = await ReadWordsAsync(SpProRegisters.UnitInfo, 4, cancellationToken).ConfigureAwait(false);
        return _unitInfo = SpProUnitInfo.FromWords(words);
    }

    /// <summary>Reads the inverter's full configuration. Read-only; there is no configuration-write path.</summary>
    public Task<SpProConfiguration> ReadConfigurationAsync(CancellationToken cancellationToken = default)
        => SpProConfigReader.ReadAsync(this, cancellationToken);

    public async Task<SpProClockReading> ReadClockAsync(CancellationToken cancellationToken = default)
    {
        var words = await ReadWordsAsync(SpProRegisters.ClockRead, SpProClock.ReadWordCount, cancellationToken).ConfigureAwait(false);
        return new SpProClockReading(SpProClock.Decode(words, DateTime.Now.Year), SpProClock.DecodeDayOfWeek(words), words);
    }

    /// <summary>Sets the SP PRO clock. The inverter keeps local wall-clock time, so pass local time.</summary>
    public Task SetClockAsync(DateTime localTime, CancellationToken cancellationToken = default)
        => WriteWordsAsync(SpProRegisters.ClockWrite, SpProClock.Encode(localTime), cancellationToken);

    /// <summary>Tells the SP PRO that we are leaving, as SP LINK does on disconnect. Best effort.</summary>
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_linkPort is not (1 or 2) || !NotifyOnDisconnect) return;
        try
        {
            var register = _linkPort == 1 ? SpProRegisters.Port1Disconnect : SpProRegisters.Port2Disconnect;
            await WriteWordsAsync(register, new ushort[] { 1 }, cancellationToken).ConfigureAwait(false);
        }
        catch (SpProException)
        {
            // Nothing useful to do if the goodbye is lost.
        }
        finally
        {
            _linkPort = -1;
            Connection = null;
        }
    }

    public ValueTask DisposeAsync() => Transport.DisposeAsync();
}
