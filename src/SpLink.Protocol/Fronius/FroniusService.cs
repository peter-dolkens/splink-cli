using System.Net;

namespace SpLink.Fronius;

/// <summary>The outcome of querying one Fronius inverter.</summary>
public sealed record FroniusResult(
    string Name, string Host, DateTimeOffset TakenAt, FroniusReading? Reading, string? Error,
    string? CustomName = null, double? RatedWatts = null)
{
    public bool Healthy => Error is null && Reading is not null;
}

/// <summary>
/// Queries Fronius inverters on demand.
/// <para>
/// Unlike the SP PRO — whose serial link admits a single session, forcing a background poller — the Solar
/// API is stateless HTTP, so readings are fetched per request and are always current. A short cache only
/// coalesces bursts (a metrics scrape and a dashboard arriving together) rather than introducing staleness.
/// </para>
/// <para>
/// Inverters are queried concurrently and isolated: one that is powered down, unplugged or simply slow
/// yields an error on its own entry within the timeout, and never throws or affects the others.
/// </para>
/// </summary>
public sealed class FroniusService : IAsyncDisposable
{
    private readonly FroniusClient _client;
    private readonly HttpClient _http;
    private readonly Dictionary<string, (string? Name, double? Rated)> _identity = new();
    private readonly Lock _gate = new();
    private IReadOnlyList<FroniusResult>? _cached;
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private Task<IReadOnlyList<FroniusResult>>? _inFlight;
    private bool _asleep;

    public FroniusService(IReadOnlyList<FroniusInverterConfig> inverters, TimeSpan? requestTimeout = null)
    {
        Inverters = inverters;
        // The GEN24 compresses the Solar API's JSON when asked: about 1.9 KB per realtime read
        // becomes about 0.45 KB, which adds up at one read per inverter every couple of seconds
        // over a metered tunnel. Connections are kept alive (the handler's default) and pooled.
        var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All };
        // Fail fast: an unreachable inverter must not hold up the caller's request.
        _http = new HttpClient(handler) { Timeout = requestTimeout ?? TimeSpan.FromSeconds(4) };
        _client = new FroniusClient(_http);
    }

    public IReadOnlyList<FroniusInverterConfig> Inverters { get; }

    /// <summary>How long a reading may be reused to coalesce concurrent callers. Zero disables caching.</summary>
    public TimeSpan CacheFor { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a reading is reused while every inverter is asleep (no AC output and next to no
    /// voltage on any string: night). Nothing changes then, so polling every couple of seconds
    /// only spends tunnel traffic. The first round that shows the strings coming up or any power
    /// switches straight back to <see cref="CacheFor"/>. Zero disables the back-off.
    /// </summary>
    public TimeSpan IdleInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>String voltage at or below which an inverter producing nothing counts as asleep.</summary>
    public double IdleDcVolts { get; set; } = 5.0;

    /// <summary>True while the last round found every inverter asleep and polling is backed off.</summary>
    public bool Asleep
    {
        get { lock (_gate) return _asleep; }
    }

    public Action<string>? Log { get; set; }

    /// <summary>
    /// Returns the current readings, fetching only if the cache has expired.
    /// <para>
    /// Single-flight: callers arriving while a fetch is in progress join that fetch rather than
    /// starting another. Without this, a burst of concurrent requests would each miss the cache
    /// and stampede the inverters — and since the bridge is published on a public hostname, that
    /// burst is not under our control. Together with the cache this bounds inverter traffic to at
    /// most one round of requests per <see cref="CacheFor"/> window however often we are called.
    /// </para>
    /// </summary>
    /// <summary>The last completed round of readings, however old (each carries its own taken_at), or null before the first. Never fetches.</summary>
    public IReadOnlyList<FroniusResult>? Latest
    {
        get { lock (_gate) return _cached; }
    }

    /// <summary>
    /// <see cref="ReadAllAsync"/> with a deadline, for callers that must not be held up by a slow
    /// inverter (the fast path). If the round has not finished within <paramref name="budget"/>
    /// this returns <see cref="Latest"/> instead; the round carries on and refreshes the cache for
    /// the next caller. Each result keeps its own timestamp, so a consumer can see it is older.
    /// </summary>
    public async Task<IReadOnlyList<FroniusResult>?> ReadWithinAsync(TimeSpan budget, CancellationToken cancellationToken = default)
    {
        var round = ReadAllAsync(CancellationToken.None);
        if (!round.IsCompleted)
        {
            try { await Task.WhenAny(round, Task.Delay(budget, cancellationToken)).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            if (!round.IsCompleted) return Latest;
        }
        return await round.ConfigureAwait(false);
    }

    public Task<IReadOnlyList<FroniusResult>> ReadAllAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            var reuseFor = _asleep && IdleInterval > CacheFor ? IdleInterval : CacheFor;
            if (_cached is not null && DateTimeOffset.Now - _cachedAt < reuseFor)
                return Task.FromResult(_cached);
            return _inFlight ??= FetchAsync();
        }
    }

    private async Task<IReadOnlyList<FroniusResult>> FetchAsync()
    {
        try
        {
            // Deliberately not tied to any caller's token: one participant giving up must not
            // cancel the shared fetch for everyone else. HttpClient.Timeout still bounds it.
            var results = await Task.WhenAll(
                Inverters.Select(i => ReadOneAsync(i, CancellationToken.None))).ConfigureAwait(false);
            bool? changed = null;
            lock (_gate)
            {
                var asleep = IdleInterval > TimeSpan.Zero && IsAsleep(results, _cached, IdleDcVolts);
                if (asleep != _asleep) changed = asleep;
                _asleep = asleep;
                _cached = results;
                _cachedAt = DateTimeOffset.Now;
            }
            if (changed is true)
                Log?.Invoke($"fronius: every inverter is asleep (no AC power, strings at or below {IdleDcVolts:0.#} V); "
                            + $"polling every {IdleInterval.TotalSeconds:0.#}s until they wake");
            else if (changed is false)
                Log?.Invoke($"fronius: inverters waking ({Describe(results)}); polling on demand again");
            return results;
        }
        finally
        {
            lock (_gate) _inFlight = null;
        }
    }

    /// <summary>
    /// The back-off rule. Every inverter must have answered (an unreachable one is a fault to keep
    /// looking at, not a sign of night), with no AC power and every string at or below
    /// <paramref name="idleDcVolts"/>, and no string may have risen by a volt or more since the
    /// previous round: at first light the strings climb before any power flows, and that climb
    /// alone ends the back-off.
    /// </summary>
    internal static bool IsAsleep(IReadOnlyList<FroniusResult> round, IReadOnlyList<FroniusResult>? previous, double idleDcVolts)
    {
        if (round.Count == 0) return false;
        foreach (var r in round)
        {
            if (r.Reading is not { } reading || r.Error is not null) return false;
            if (reading.AcPowerWatts is > 0) return false;
            var volts = MaxStringVolts(reading);
            if (volts > idleDcVolts) return false;
            var before = previous?.FirstOrDefault(p => p.Name == r.Name)?.Reading;
            if (before is not null && volts - MaxStringVolts(before) >= 1.0) return false;
        }
        return true;
    }

    private static double MaxStringVolts(FroniusReading reading) =>
        reading.Strings.Count == 0 ? 0 : reading.Strings.Max(s => s.Volts ?? 0);

    private static string Describe(IReadOnlyList<FroniusResult> round) => string.Join(", ", round.Select(r =>
        r.Reading is { } x ? $"{r.Name} {x.AcPowerWatts ?? 0:0} W {MaxStringVolts(x):0.#} V" : $"{r.Name} {r.Error ?? "no reading"}"));

    /// <summary>Never throws: a failure is returned as the result's <see cref="FroniusResult.Error"/>.</summary>
    private async Task<FroniusResult> ReadOneAsync(FroniusInverterConfig inverter, CancellationToken cancellationToken)
    {
        try
        {
            var reading = await _client.ReadAsync(inverter.Host, cancellationToken).ConfigureAwait(false);

            // Identity is static, so look it up once per inverter and only after it has answered.
            (string? Name, double? Rated) identity;
            lock (_gate) _identity.TryGetValue(inverter.Name, out identity);
            if (identity.Name is null)
            {
                identity = await _client.ReadInfoAsync(inverter.Host, cancellationToken).ConfigureAwait(false);
                lock (_gate) _identity[inverter.Name] = identity;
            }

            return new FroniusResult(inverter.Name, inverter.Host, DateTimeOffset.Now, reading, null, identity.Name, identity.Rated);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new FroniusResult(inverter.Name, inverter.Host, DateTimeOffset.Now, null, "request cancelled");
        }
        catch (Exception ex)
        {
            return new FroniusResult(inverter.Name, inverter.Host, DateTimeOffset.Now, null, ex.Message);
        }
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}
