using SpLink.Protocol;
using SpLink.Protocol.Simulation;
using SpLink.Protocol.Transport;

namespace SpLink.Protocol.Tests;

public class SpProSessionTests
{
    [Fact]
    public async Task Full_reads_recover_after_a_reconnect()
    {
        // Regression: the log watcher kept the first connection's client, so once the link was
        // dropped and re-opened every log check read a disposed stream, failed the snapshot and
        // dropped the link again -- forever. Seen in the field as "sp pro read failed: Cannot
        // access a disposed object" every ~13 s for days, with only the fast path still working.
        var transports = new List<FakeSpPro>();
        await using var session = new SpProSession(() =>
        {
            var fake = new FakeSpPro { LinkPort = 2 };
            transports.Add(fake);
            return Task.FromResult<ISpProTransport>(fake);
        })
        {
            CacheFor = TimeSpan.Zero,
            LogCheckInterval = TimeSpan.Zero, // check the logs on every read, as a due check would
        };

        var first = await session.ReadAsync();
        Assert.True(first.Healthy, first.Error);

        // Any failure closes the link; here a fast read on a dropped connection.
        transports[0].Dropped = true;
        Assert.Null(await session.ReadFastAsync());
        Assert.False(session.Connected);
        Assert.True(transports[0].Disposed);

        var second = await session.ReadAsync();
        Assert.True(second.Healthy, second.Error);
        Assert.Equal(2, transports.Count);
        Assert.True(session.Connected);

        var third = await session.ReadAsync();
        Assert.True(third.Healthy, third.Error);
        Assert.Equal(2, transports.Count); // no reconnect loop
    }

    [Fact]
    public async Task A_fast_read_does_not_wait_for_a_whole_slow_read()
    {
        // A full read with everything due (live, clock, today, the nine-block sweep, the log
        // check) is dozens of round trips. A fast read arriving part-way through must get the
        // link at the next gap, not after the lot, and must use the same single session.
        var transports = new List<FakeSpPro>();
        await using var session = new SpProSession(() =>
        {
            var fake = new FakeSpPro { LinkPort = 2, ResponseDelay = TimeSpan.FromMilliseconds(15) };
            transports.Add(fake);
            return Task.FromResult<ISpProTransport>(fake);
        })
        {
            CacheFor = TimeSpan.Zero,
            FastCacheFor = TimeSpan.Zero,
        };

        Assert.NotNull(await session.ReadFastAsync());          // connect up front
        int baseline;
        lock (transports[0].RequestLog) baseline = transports[0].RequestLog.Count;

        var full = session.ReadAsync();
        await Task.Delay(100);                                   // well into the full read
        Assert.False(full.IsCompleted, "the full read should still be running");

        var fast = await session.ReadFastAsync();
        Assert.NotNull(fast);
        Assert.False(full.IsCompleted, "the fast read should have finished first");

        var snapshot = await full;
        Assert.True(snapshot.Healthy, snapshot.Error);
        Assert.Single(transports);                               // never a second session

        // The fast read went out in the middle of the full read's traffic, not after it.
        List<byte[]> log;
        lock (transports[0].RequestLog) log = [.. transports[0].RequestLog.Skip(baseline)];
        var fastAt = log.FindIndex(r => SpProFrame.Address(r) == SpProRegisters.NowBlock
                                        && SpProFrame.WordCount(r) == SpProRegisters.FastWindows[0].Count);
        Assert.InRange(fastAt, 1, log.Count - 2);
    }

    [Fact]
    public async Task Concurrent_full_reads_still_share_one_read()
    {
        var transports = new List<FakeSpPro>();
        await using var session = new SpProSession(() =>
        {
            var fake = new FakeSpPro { LinkPort = 2, ResponseDelay = TimeSpan.FromMilliseconds(5) };
            transports.Add(fake);
            return Task.FromResult<ISpProTransport>(fake);
        })
        {
            CacheFor = TimeSpan.FromSeconds(30),
            FastCacheFor = TimeSpan.Zero,
        };

        var fulls = Enumerable.Range(0, 3).Select(_ => session.ReadAsync()).ToList();
        var fasts = Enumerable.Range(0, 3).Select(_ => session.ReadFastAsync()).ToList();
        var snapshots = await Task.WhenAll(fulls);
        Assert.All(await Task.WhenAll(fasts), Assert.NotNull);

        // The later full reads waited for the first and answered from its snapshot.
        Assert.All(snapshots, s => Assert.Same(snapshots[0], s));
        Assert.Single(transports);
    }

    [Fact]
    public async Task The_fake_behaves_like_a_disposed_stream()
    {
        var fake = new FakeSpPro();
        await fake.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => fake.WriteAsync(new byte[] { 1 }).AsTask());
    }
}
