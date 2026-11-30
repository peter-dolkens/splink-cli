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
    public async Task The_fake_behaves_like_a_disposed_stream()
    {
        var fake = new FakeSpPro();
        await fake.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => fake.WriteAsync(new byte[] { 1 }).AsTask());
    }
}
