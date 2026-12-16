using CnoawaProtocol;
using Xunit;

namespace Cnoawa.Tests;

public class StartClockTests
{
    [Theory]
    [InlineData(100, 1, 0)]
    [InlineData(-70000000, 48, 320)]
    [InlineData(7891234, 240, 1500)]
    public void QueuingAndClockOriginsDoNotMoveTheAudioZero(double offset, double latency, double hostQueue)
    {
        const double sent = 90000000;
        var clock = new StartClock();
        clock.Reset(4);
        var probe = clock.Probe(sent)!;
        probe.HostReceivedMs = sent + offset + latency;
        probe.HostSentMs = probe.HostReceivedMs + hostQueue;
        clock.Observe(probe, sent + latency * 2 + hostQueue);

        // A later, more asymmetric sample should lose to the shorter RTT.
        clock.Observe(new ClockProbeMessage
        {
            Round = 4, ClientSentMs = sent + 2200,
            HostReceivedMs = sent + offset + 3000, HostSentMs = sent + offset + 3000
        }, sent + 3010);
        double target = sent + 8000;
        clock.Apply(new StartStatusMessage { Round = 4, Loaded = 1, Total = 2 }, sent + 4000);
        Assert.True(clock.Waiting);
        clock.Apply(new StartStatusMessage { Round = 4, Loaded = 2, Total = 2, AudioZeroMs = target + offset },
            sent + 5000 + latency);
        Assert.False(clock.Waiting);
        Assert.Equal(target, clock.LocalAudioZeroMs);
        Assert.Null(clock.Probe(sent + 6000, force: true));
    }

    [Fact]
    public void StartIsLatchedOnceAndClearedAcrossRounds()
    {
        var clock = new StartClock();
        clock.Reset(1);
        clock.Observe(new ClockProbeMessage { Round = 1, ClientSentMs = 300, HostReceivedMs = 1000, HostSentMs = 1000 }, 320);
        var msg = new StartStatusMessage { Round = 1, Loaded = 2, Total = 2, AudioZeroMs = 4000 };
        clock.Apply(msg, 3370);
        Assert.Equal(3310, clock.LocalAudioZeroMs); // late dispatch: immediately catch up
        msg.AudioZeroMs = 5200;
        clock.Apply(msg, 3450);
        Assert.Equal(3310, clock.LocalAudioZeroMs);
        clock.Reset(2);
        clock.Apply(msg, 3500);
        Assert.False(clock.Synchronized);
        Assert.Null(clock.LocalAudioZeroMs);
        clock.Reset();
        Assert.Null(clock.Probe(5000));
    }
}
