using System.Net;
using System.Text;
using SpLink.Fronius;
using Xunit;

namespace SpLink.Protocol.Tests;

public class FroniusTests
{
    /// <summary>A real GetInverterRealtimeData response, including the nulls a Fronius actually returns.</summary>
    private const string RealResponse = """
    {"Body":{"Data":{
      "DAY_ENERGY":{"Unit":"Wh","Value":null},
      "DeviceStatus":{"ErrorCode":1130,"InverterState":"Running","StatusCode":7},
      "FAC":{"Unit":"Hz","Value":50.00068664550781},
      "IAC":{"Unit":"A","Value":0.8940709829330444},
      "IDC":{"Unit":"A","Value":0.008169181644916534},
      "IDC_2":{"Unit":"A","Value":0.7884265184402466},
      "IDC_3":{"Unit":"A","Value":null},
      "PAC":{"Unit":"W","Value":200.6156768798828},
      "SAC":{"Unit":"VA","Value":215.1112823486328},
      "TOTAL_ENERGY":{"Unit":"Wh","Value":11122.9},
      "UAC":{"Unit":"V","Value":240.58},
      "UDC":{"Unit":"V","Value":330.9},
      "UDC_2":{"Unit":"V","Value":359.6}
    }},"Head":{"Status":{"Code":0,"Reason":"","UserMessage":""},"Timestamp":"2026-10-03T05:28:17+00:00"}}
    """;

    [Fact]
    public async Task Decodes_a_real_solar_api_response_including_nulls()
    {
        await using var server = new FakeFronius(RealResponse);
        using var http = new HttpClient();
        var reading = await new FroniusClient(http).ReadAsync(server.Host);

        Assert.Equal(200.616, reading.AcPowerWatts!.Value, 3);
        Assert.Equal(240.58, reading.AcVolts!.Value, 2);
        Assert.Equal(50.0007, reading.AcFrequencyHz!.Value, 4);
        Assert.Equal(11122.9, reading.TotalEnergyWh!.Value, 1);
        // The inverter genuinely reports null here; it must not become zero.
        Assert.Null(reading.DayEnergyWh);
        Assert.Equal("Running", reading.InverterState);
        Assert.Equal(1130, reading.ErrorCode);
        Assert.True(reading.HasError);

        // Only the two populated strings should appear; IDC_3/UDC_3 are null.
        Assert.Equal(2, reading.Strings.Count);
        Assert.Equal(330.9, reading.Strings[0].Volts!.Value, 1);
        Assert.Equal(359.6 * 0.7884265184402466, reading.Strings[1].Watts!.Value, 3);
    }

    [Fact]
    public async Task An_unreachable_inverter_is_an_error_not_a_crash()
    {
        var service = new FroniusService([new FroniusInverterConfig("dead", "127.0.0.1:1")], TimeSpan.FromMilliseconds(400));
        await using (service)
        {
            var results = await service.ReadAllAsync();

            var dead = Assert.Single(results);
            Assert.False(dead.Healthy);
            Assert.NotNull(dead.Error);
            Assert.Null(dead.Reading);
        }
    }

    [Fact]
    public async Task One_inverter_failing_does_not_affect_the_others()
    {
        await using var good = new FakeFronius(RealResponse);
        var service = new FroniusService(
            [new FroniusInverterConfig("good", good.Host), new FroniusInverterConfig("dead", "127.0.0.1:1")],
            TimeSpan.FromMilliseconds(500));

        await using (service)
        {
            var results = (await service.ReadAllAsync()).ToDictionary(r => r.Name);

            Assert.True(results["good"].Healthy);
            Assert.Equal(200.616, results["good"].Reading!.AcPowerWatts!.Value, 3);
            Assert.False(results["dead"].Healthy);
        }
    }

    [Fact]
    public async Task Malformed_json_is_reported_rather_than_thrown()
    {
        await using var server = new FakeFronius("not json at all");
        var service = new FroniusService([new FroniusInverterConfig("bad", server.Host)]);
        await using (service)
        {
            var result = Assert.Single(await service.ReadAllAsync());
            Assert.False(result.Healthy);
            Assert.NotNull(result.Error);
        }
    }

    [Fact]
    public async Task Repeated_reads_inside_the_cache_window_hit_the_inverter_once()
    {
        await using var server = new FakeFronius(RealResponse);
        var service = new FroniusService([new FroniusInverterConfig("a", server.Host)]) { CacheFor = TimeSpan.FromSeconds(30) };
        await using (service)
        {
            await service.ReadAllAsync();
            await service.ReadAllAsync();
            await service.ReadAllAsync();
            // One live read plus the one-off identity lookup.
            Assert.Equal(2, server.Requests);
        }
    }

    [Fact]
    public async Task Concurrent_callers_do_not_stampede_the_inverters()
    {
        // The bridge is published publicly, so request volume is not under our control.
        // Twenty simultaneous callers must still produce exactly one round of inverter traffic.
        await using var server = new FakeFronius(RealResponse) { DelayMs = 150 };
        var service = new FroniusService([new FroniusInverterConfig("a", server.Host)]);
        await using (service)
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => service.ReadAllAsync()));

            Assert.All(results, r => Assert.True(r.Single().Healthy));
            // One live read plus the one-off identity lookup — not twenty of each.
            Assert.Equal(2, server.Requests);
        }
    }

    [Fact]
    public async Task A_cancelled_caller_does_not_abort_the_shared_fetch()
    {
        await using var server = new FakeFronius(RealResponse) { DelayMs = 200 };
        var service = new FroniusService([new FroniusInverterConfig("a", server.Host)]);
        await using (service)
        {
            using var cts = new CancellationTokenSource();
            var giverUpper = service.ReadAllAsync(cts.Token);
            var stayer = service.ReadAllAsync();
            await cts.CancelAsync();

            // The shared fetch is not bound to any one caller's token, so it still completes.
            Assert.True((await stayer).Single().Healthy);
        }
    }

    [Fact]
    public async Task A_slow_round_serves_the_last_reading_within_the_budget()
    {
        await using var server = new FakeFronius(RealResponse) { DelayMs = 3000 };
        var service = new FroniusService([new FroniusInverterConfig("a", server.Host)]) { CacheFor = TimeSpan.Zero };
        await using (service)
        {
            // Nothing read yet and the inverter is slow: nothing to give, rather than waiting.
            var started = DateTimeOffset.Now;
            Assert.Null(await service.ReadWithinAsync(TimeSpan.FromMilliseconds(100)));
            Assert.True(DateTimeOffset.Now - started < TimeSpan.FromMilliseconds(2000));

            var first = (await service.ReadAllAsync()).Single();   // let a round complete
            Assert.True(first.Healthy);

            started = DateTimeOffset.Now;
            var served = await service.ReadWithinAsync(TimeSpan.FromMilliseconds(100));
            Assert.True(DateTimeOffset.Now - started < TimeSpan.FromMilliseconds(2000));
            Assert.Equal(first.TakenAt, Assert.Single(served!).TakenAt);   // the previous round, with its own age

            server.DelayMs = 0;
            await service.ReadAllAsync();   // the slow round finishes and a fast one follows
            var fresh = await service.ReadWithinAsync(TimeSpan.FromSeconds(5));
            Assert.True(Assert.Single(fresh!).TakenAt > first.TakenAt);
        }
    }

    /// <summary>The same inverter at night: asleep, a fraction of a volt on each string.</summary>
    private static string Night(double udc = 0.47, double pac = 0.0) => $$$"""
    {"Body":{"Data":{
      "DeviceStatus":{"ErrorCode":0,"InverterState":"Sleeping","StatusCode":13},
      "IDC":{"Unit":"A","Value":0.0},"IDC_2":{"Unit":"A","Value":0.0},
      "PAC":{"Unit":"W","Value":{{{pac}}}},
      "TOTAL_ENERGY":{"Unit":"Wh","Value":138137.8},
      "UAC":{"Unit":"V","Value":240.6},
      "UDC":{"Unit":"V","Value":{{{udc}}}},"UDC_2":{"Unit":"V","Value":0.28}
    }},"Head":{"Status":{"Code":0,"Reason":"","UserMessage":""},"Timestamp":"2026-12-01T12:25:30+00:00"}}
    """;

    [Fact]
    public async Task Asks_for_compression_and_decodes_a_gzipped_reply()
    {
        await using var server = new FakeFronius(RealResponse) { Gzip = true };
        var service = new FroniusService([new FroniusInverterConfig("a", server.Host)]);
        await using (service)
        {
            var result = Assert.Single(await service.ReadAllAsync());
            Assert.True(result.Healthy, result.Error);
            Assert.Equal(200.616, result.Reading!.AcPowerWatts!.Value, 3);
            Assert.Contains("gzip", server.LastAcceptEncoding);
            Assert.True(server.GzippedReplies > 0);
        }
    }

    private static FroniusResult Result(string name, FroniusReading? reading, string? error = null) =>
        new(name, "h", DateTimeOffset.Now, reading, error);

    private static FroniusReading Reading(double? pac, params double?[] volts) => new()
    {
        AcPowerWatts = pac,
        Strings = [.. volts.Select((v, i) => new FroniusString(i + 1, v, 0))],
    };

    [Fact]
    public void Asleep_only_when_every_inverter_is_dark()
    {
        var night = Reading(0, 0.47, 0.28);
        Assert.True(FroniusService.IsAsleep([Result("l", night), Result("r", night)], null, 5));
        Assert.True(FroniusService.IsAsleep([Result("l", Reading(null))], null, 5));        // no strings reported
        // One unit producing, or one with its strings up, keeps the fast cadence.
        Assert.False(FroniusService.IsAsleep([Result("l", night), Result("r", Reading(12, 0.4))], null, 5));
        Assert.False(FroniusService.IsAsleep([Result("l", night), Result("r", Reading(0, 180))], null, 5));
        // An unanswering inverter is a fault to keep watching, not a sign of night.
        Assert.False(FroniusService.IsAsleep([Result("l", night), Result("r", null, "timeout")], null, 5));
        Assert.False(FroniusService.IsAsleep([], null, 5));
    }

    [Fact]
    public void Rising_string_voltage_ends_the_back_off_before_any_power()
    {
        var before = new[] { Result("l", Reading(0, 0.47)) };
        Assert.True(FroniusService.IsAsleep([Result("l", Reading(0, 0.49))], before, 5));   // noise
        Assert.False(FroniusService.IsAsleep([Result("l", Reading(0, 2.1))], before, 5));   // first light
    }

    [Fact]
    public async Task Backs_off_while_asleep_and_resumes_when_the_strings_come_up()
    {
        await using var server = new FakeFronius(Night());
        var lines = new List<string>();
        var service = new FroniusService([new FroniusInverterConfig("a", server.Host)])
        {
            CacheFor = TimeSpan.Zero,
            IdleInterval = TimeSpan.FromMilliseconds(400),
            Log = lines.Add,
        };
        await using (service)
        {
            var first = Assert.Single(await service.ReadAllAsync());
            Assert.True(service.Asleep);
            var requests = server.Requests;

            // Asleep: the round is reused, with its own timestamp, instead of re-polling.
            var again = Assert.Single(await service.ReadAllAsync());
            Assert.Equal(first.TakenAt, again.TakenAt);
            Assert.Equal(first.TakenAt, Assert.Single((await service.ReadWithinAsync(TimeSpan.FromSeconds(1)))!).TakenAt);
            Assert.Equal(requests, server.Requests);

            // After the idle interval it polls again; dawn shows on the strings first.
            await Task.Delay(500);
            server.Body = Night(udc: 160);
            var dawn = Assert.Single(await service.ReadAllAsync());
            Assert.True(dawn.TakenAt > first.TakenAt);
            Assert.False(service.Asleep);

            // Awake: every call reads afresh again (CacheFor is zero here).
            requests = server.Requests;
            await service.ReadAllAsync();
            Assert.True(server.Requests > requests);
            Assert.Equal(2, lines.Count);   // one line going to sleep, one waking
        }
    }

    [Fact]
    public async Task A_zero_idle_interval_disables_the_back_off()
    {
        await using var server = new FakeFronius(Night());
        var service = new FroniusService([new FroniusInverterConfig("a", server.Host)])
        {
            CacheFor = TimeSpan.Zero,
            IdleInterval = TimeSpan.Zero,
        };
        await using (service)
        {
            await service.ReadAllAsync();
            Assert.False(service.Asleep);
            var requests = server.Requests;
            await service.ReadAllAsync();
            Assert.True(server.Requests > requests);
        }
    }

    [Theory]
    [InlineData("a=1.2.3.4", 1)]
    [InlineData("a=1.2.3.4,b=5.6.7.8", 2)]
    public void Inline_configuration_parses(string spec, int expected)
        => Assert.Equal(expected, BridgeConfig.ParseInline(spec).Count);

    [Theory]
    [InlineData("noequals")]
    [InlineData("=1.2.3.4")]
    [InlineData("name=")]
    public void Malformed_inline_configuration_is_rejected(string spec)
        => Assert.Throws<FroniusException>(() => BridgeConfig.ParseInline(spec));

    /// <summary>A minimal stand-in for a Fronius inverter's Solar API.</summary>
    private sealed class FakeFronius : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private int _requests;
        private int _gzipped;

        /// <summary>Artificial latency, so concurrency behaviour is observable.</summary>
        public int DelayMs { get; set; }

        /// <summary>The response served; can be changed between requests.</summary>
        public string Body { get; set; }

        /// <summary>Compress the reply when the client says it accepts gzip, as the GEN24 does.</summary>
        public bool Gzip { get; set; }

        public string LastAcceptEncoding { get; private set; } = "";
        public int GzippedReplies => Volatile.Read(ref _gzipped);

        public FakeFronius(string body)
        {
            Body = body;
            var port = Random.Shared.Next(20000, 40000);
            Host = $"127.0.0.1:{port}";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync(); } catch (Exception) { return; }
                    Interlocked.Increment(ref _requests);
                    if (DelayMs > 0) await Task.Delay(DelayMs);
                    var bytes = Encoding.UTF8.GetBytes(Body);
                    LastAcceptEncoding = ctx.Request.Headers["Accept-Encoding"] ?? "";
                    if (Gzip && LastAcceptEncoding.Contains("gzip"))
                    {
                        using var ms = new MemoryStream();
                        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest))
                            gz.Write(bytes);
                        bytes = ms.ToArray();
                        ctx.Response.AddHeader("Content-Encoding", "gzip");
                        Interlocked.Increment(ref _gzipped);
                    }
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = bytes.Length;
                    try { ctx.Response.OutputStream.Write(bytes); ctx.Response.Close(); } catch (Exception) { }
                }
            });
        }

        public string Host { get; }
        public int Requests => Volatile.Read(ref _requests);

        public ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch (Exception) { }
            _cts.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
