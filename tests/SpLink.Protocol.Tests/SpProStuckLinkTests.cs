using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using SpLink.Cli;
using SpLink.Protocol;
using SpLink.Protocol.Simulation;
using SpLink.Protocol.Transport;

namespace SpLink.Protocol.Tests;

/// <summary>
/// Stuck SP PRO reads: the round-trip deadline, the lock supervisor, the instant /health, and the
/// one-session rule throughout. The fake link can go silent (honours cancellation) or stick
/// (ignores cancellation and disposal), which is the worst case.
/// </summary>
public class SpProStuckLinkTests
{
    /// <summary>Opens fakes and records any moment two were alive at once (the SP PRO admits one session).</summary>
    private sealed class Link
    {
        public readonly List<FakeSpPro> Transports = [];
        public int Overlaps;
        public Func<CancellationToken, Task<ISpProTransport>>? Override;

        public Task<ISpProTransport> Open(CancellationToken ct)
        {
            if (Override is { } custom) return custom(ct);
            lock (Transports)
            {
                if (Transports.Any(t => !t.Disposed)) Overlaps++;
                var fake = new FakeSpPro { LinkPort = 2 };
                Transports.Add(fake);
                return Task.FromResult<ISpProTransport>(fake);
            }
        }

        public FakeSpPro this[int i] { get { lock (Transports) return Transports[i]; } }
        public int Count { get { lock (Transports) return Transports.Count; } }
    }

    private static SpProSession NewSession(Link link) => new(link.Open)
    {
        CacheFor = TimeSpan.Zero,
        FastCacheFor = TimeSpan.Zero,
    };

    [Fact]
    public async Task A_silent_link_hits_the_deadline_then_the_next_read_reconnects()
    {
        var link = new Link();
        await using var session = NewSession(link);
        session.RoundTripDeadline = TimeSpan.FromMilliseconds(300); // under the channel's 3 × 1 s retries

        Assert.NotNull(await session.ReadFastAsync());
        link[0].Silent = true;

        var watch = Stopwatch.StartNew();
        Assert.Null(await session.ReadFastAsync());
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(2));
        Assert.True(link[0].Disposed);
        Assert.Equal(1, session.GetHealth().DeadlineTimeouts);
        Assert.Equal("degraded", session.GetHealth().Status);

        Assert.NotNull(await session.ReadFastAsync());
        Assert.Equal(2, link.Count);
        Assert.Equal(0, link.Overlaps);
        Assert.Equal("ok", session.GetHealth().Status);
    }

    [Fact]
    public async Task The_deadline_holds_even_when_the_transport_ignores_cancellation()
    {
        var link = new Link();
        await using var session = NewSession(link);
        session.RoundTripDeadline = TimeSpan.FromMilliseconds(300);

        var first = await session.ReadAsync();
        Assert.True(first.Healthy, first.Error);
        link[0].Stuck = true;

        var watch = Stopwatch.StartNew();
        var failed = await session.ReadAsync();
        Assert.False(failed.Healthy);
        Assert.Contains("deadline", failed.Error);
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(2));
        Assert.True(link[0].Disposed);

        var again = await session.ReadAsync();
        Assert.True(again.Healthy, again.Error);
        Assert.Equal(2, link.Count);
        Assert.Equal(0, link.Overlaps);
        link[0].Unstick();
    }

    [Fact]
    public async Task The_supervisor_breaks_a_lock_held_past_the_limit()
    {
        var link = new Link();
        await using var session = NewSession(link);
        session.RoundTripDeadline = TimeSpan.Zero;                 // only the supervisor can save it
        session.LockLimit = TimeSpan.FromMilliseconds(300);
        session.SupervisorPeriod = TimeSpan.FromMilliseconds(50);

        // Warm up first: the first full read JITs the decoders, which under a parallel test run can
        // take longer than this tiny limit without a round trip completing.
        var warm = await session.ReadAsync();
        Assert.True(warm.Healthy, warm.Error);
        using var stop = new CancellationTokenSource();
        var supervisor = session.RunSupervisorAsync(stop.Token);
        link[0].Stuck = true;

        // A full read sticks holding the lock; a fast read queues behind it.
        var full = session.ReadAsync();
        await Task.Delay(100);
        var fast = session.ReadFastAsync();
        await Task.Delay(50);
        Assert.False(full.IsCompleted);
        Assert.Equal("full read", session.GetHealth().LockHolder);

        var snapshot = await full.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(snapshot.Healthy);
        Assert.Contains("reset by the supervisor", snapshot.Error);

        // The queued fast read gets the released lock and a fresh connection, but only once the
        // old one is closed (the supervisor closes it off-thread; the reconnect waits for that).
        Assert.NotNull(await fast.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(link[0].Disposed);
        Assert.Equal(2, link.Count);
        Assert.Equal(0, link.Overlaps);
        Assert.Equal(1, session.GetHealth().LinkResets);

        var next = await session.ReadAsync();
        Assert.True(next.Healthy, next.Error);
        Assert.Equal(2, link.Count);

        // The abandoned read, if it ever wakes, must not touch the lock or the new link.
        link[0].Unstick();
        await Task.Delay(100);
        Assert.NotNull(await session.ReadFastAsync().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True((await session.ReadAsync().WaitAsync(TimeSpan.FromSeconds(2))).Healthy);
        Assert.Equal(2, link.Count);
        Assert.Equal(0, link.Overlaps);

        stop.Cancel();
        await supervisor;
    }

    [Fact]
    public async Task A_stuck_fast_read_lent_the_link_by_a_full_read_is_broken_and_the_full_read_fails_cleanly()
    {
        var link = new Link();
        await using var session = NewSession(link);
        session.RoundTripDeadline = TimeSpan.Zero;
        session.LockLimit = TimeSpan.FromMilliseconds(300);
        session.SupervisorPeriod = TimeSpan.FromMilliseconds(50);
        using var stop = new CancellationTokenSource();
        var supervisor = session.RunSupervisorAsync(stop.Token);

        Assert.NotNull(await session.ReadFastAsync());
        link[0].ResponseDelay = TimeSpan.FromMilliseconds(15);
        var full = session.ReadAsync();        // everything due: dozens of round trips
        await Task.Delay(60);
        link[0].Stuck = true;                  // the next read on the wire (the fast one, or the full) sticks
        var fast = session.ReadFastAsync();

        // Both come back (one of them failed by the supervisor), neither hangs.
        Assert.NotNull(await full.WaitAsync(TimeSpan.FromSeconds(5)));
        await fast.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, session.GetHealth().LinkResets);
        Assert.Null(session.GetHealth().LockHolder);

        Assert.True((await session.ReadAsync()).Healthy);
        Assert.NotNull(await session.ReadFastAsync());
        Assert.Equal(0, link.Overlaps);
        link[0].Unstick();
        stop.Cancel();
        await supervisor;
    }

    [Fact]
    public async Task Health_answers_at_once_while_a_read_hangs_and_reports_wedged_when_the_lock_is_never_freed()
    {
        var link = new Link();
        await using var session = NewSession(link);
        session.RoundTripDeadline = TimeSpan.Zero;
        session.LockLimit = TimeSpan.FromMilliseconds(300); // and no supervisor running: it stays stuck

        Assert.NotNull(await session.ReadFastAsync());
        link[0].Stuck = true;
        var hung = session.ReadFastAsync();
        await Task.Delay(50);

        var watch = Stopwatch.StartNew();
        var early = session.GetHealth();
        Assert.True(watch.ElapsedMilliseconds < 100);
        Assert.False(early.Wedged);
        Assert.Equal("fast read", early.LockHolder);

        await Task.Delay(700);
        var late = session.GetHealth();
        Assert.True(late.Wedged);
        Assert.Equal("wedged", late.Status);
        Assert.Contains("lock", late.Reason);
        Assert.False(hung.IsCompleted);
        link[0].Unstick();
    }

    [Fact]
    public async Task Health_endpoint_is_instant_during_a_hang_and_503_only_when_wedged()
    {
        var link = new Link();
        await using var session = NewSession(link);
        session.RoundTripDeadline = TimeSpan.Zero;
        session.LockLimit = TimeSpan.FromMilliseconds(400);
        var port = FreePort();
        using var stop = new CancellationTokenSource();
        var server = new JsonServer(session, port);
        var serving = server.RunAsync(stop.Token);
        using var http = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}/"), Timeout = TimeSpan.FromSeconds(5) };
        await WaitUntilListening(http);

        Assert.NotNull(await session.ReadFastAsync());
        link[0].Stuck = true;
        var hung = session.ReadFastAsync();
        await Task.Delay(50);

        var watch = Stopwatch.StartNew();
        using (var ok = await http.GetAsync("health"))
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"took {watch.Elapsed}");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            using var json = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
            Assert.Equal("ok", json.RootElement.GetProperty("status").GetString());
            Assert.Equal("fast read", json.RootElement.GetProperty("lock_holder").GetString());
            Assert.True(json.RootElement.TryGetProperty("last_success_at", out _));
            Assert.True(json.RootElement.TryGetProperty("consecutive_failures", out _));
        }

        await Task.Delay(1000);
        watch.Restart();
        using (var wedged = await http.GetAsync("health"))
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"took {watch.Elapsed}");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, wedged.StatusCode);
            using var json = JsonDocument.Parse(await wedged.Content.ReadAsStringAsync());
            Assert.Equal("wedged", json.RootElement.GetProperty("status").GetString());
        }
        Assert.False(hung.IsCompleted);

        link[0].Unstick();
        stop.Cancel();
        await serving;
    }

    [Fact]
    public async Task Requests_unanswered_by_read_errors_are_wedged()
    {
        // The 0.1.1 shape: connecting works, but every read through it fails. A restart would help.
        var link = new Link();
        await using var session = NewSession(link);
        session.StallLimit = TimeSpan.FromMilliseconds(400);
        link.Override = ct =>
        {
            lock (link.Transports)
            {
                var fake = new FakeSpPro
                {
                    LinkPort = 2,
                    CorruptReadsOf = a => a >= SpProRegisters.NowBlock && a < SpProRegisters.NowBlock + SpProRegisters.NowBlockWordCount,
                };
                if (link.Transports.Any(t => !t.Disposed)) link.Overlaps++;
                link.Transports.Add(fake);
                return Task.FromResult<ISpProTransport>(fake);
            }
        };

        var until = DateTime.UtcNow.AddMilliseconds(700);
        while (DateTime.UtcNow < until)
        {
            Assert.Null(await session.ReadFastAsync());
            await Task.Delay(50);
        }
        var health = session.GetHealth();
        Assert.True(health.Wedged, health.Reason);
        Assert.False(health.LastFailureWasConnectionError);
        Assert.Contains("fast read", health.Reason);
        Assert.Equal(0, link.Overlaps);
    }

    [Fact]
    public async Task An_unreachable_link_is_degraded_not_wedged()
    {
        var link = new Link { Override = _ => Task.FromException<ISpProTransport>(new SpProException("Cannot connect to tunnel:6640: Connection refused")) };
        await using var session = NewSession(link);
        session.StallLimit = TimeSpan.FromMilliseconds(400);

        var until = DateTime.UtcNow.AddMilliseconds(700);
        while (DateTime.UtcNow < until)
        {
            Assert.Null(await session.ReadFastAsync());
            Assert.False((await session.ReadAsync()).Healthy);
            await Task.Delay(50);
        }
        var health = session.GetHealth();
        Assert.False(health.Wedged, health.Reason);
        Assert.Equal("degraded", health.Status);
        Assert.True(health.LastFailureWasConnectionError);
        Assert.True(health.ConsecutiveFailures > 5);
        Assert.True(health.RequestsArriving);
    }

    [Fact]
    public async Task An_idle_bridge_is_not_wedged_when_requests_return()
    {
        var link = new Link();
        await using var session = NewSession(link);
        session.StallLimit = TimeSpan.FromMilliseconds(200);
        Assert.NotNull(await session.ReadFastAsync());
        await Task.Delay(500);                        // quiet spell longer than the stall limit
        Assert.NotNull(await session.ReadFastAsync());
        Assert.False(session.GetHealth().Wedged);
    }

    [Fact]
    public async Task An_open_that_ignores_cancellation_never_leads_to_two_connections()
    {
        var link = new Link();
        FakeSpPro? late = null;
        var opens = 0;
        link.Override = async ct =>
        {
            if (Interlocked.Increment(ref opens) == 1)
            {
                // Ignores the token, and connects anyway long after the session gave up on it.
                await Task.Delay(800, CancellationToken.None);
                lock (link.Transports)
                {
                    late = new FakeSpPro { LinkPort = 2 };
                    link.Transports.Add(late);
                    return late;
                }
            }
            lock (link.Transports)
            {
                if (link.Transports.Any(t => !t.Disposed)) link.Overlaps++;
                var fake = new FakeSpPro { LinkPort = 2 };
                link.Transports.Add(fake);
                return fake;
            }
        };
        await using var session = NewSession(link);
        session.ConnectTimeout = TimeSpan.FromMilliseconds(200);

        var watch = Stopwatch.StartNew();
        Assert.Null(await session.ReadFastAsync());
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(700));
        Assert.True(session.GetHealth().LastFailureWasConnectionError);

        // Until the orphaned connection has been closed, nothing opens another: requests wait for
        // the teardown (up to ConnectTimeout) and otherwise refuse. Then one reconnects.
        Assert.Null(await session.ReadFastAsync());
        Assert.Contains("not opening a second session", session.GetHealth().LastError);
        SpProFastReading? reading = null;
        for (var i = 0; i < 10 && reading is null; i++) reading = await session.ReadFastAsync();
        Assert.NotNull(reading);
        Assert.NotNull(late);
        Assert.True(late!.Disposed);
        Assert.Equal(0, link.Overlaps);
        Assert.Equal(2, link.Count);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task WaitUntilListening(HttpClient http)
    {
        for (var i = 0; i < 50; i++)
        {
            try { using var _ = await http.GetAsync("nope"); return; }
            catch (HttpRequestException) { await Task.Delay(50); }
        }
        throw new TimeoutException("the JSON server did not start");
    }
}
