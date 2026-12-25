using Pulsas.PacketProcessing.Core.Analytics;
using Xunit;

namespace Pulsas.PacketProcessing.Tests;

public class ForwardingDeclineDecisionTests
{
    [Theory]
    [InlineData(10L, 10L, 10d, 10d, false)]
    [InlineData(0L, 10L, 10d, 10d, false)]
    [InlineData(10L, 0L, 10d, 10d, false)]
    [InlineData(0L, 0L, 10d, 10d, true)]
    [InlineData(2L, 2L, 8d, 8d, true)]
    [InlineData(3L, 3L, 8d, 8d, false)]
    [InlineData(2L, 3L, 8d, 8d, false)]
    [InlineData(3L, 2L, 8d, 8d, false)]
    [InlineData(2L, 3L, 8d, 12d, true)]
    [InlineData(3L, 3L, 8d, 12d, false)]
    public void Forwarding_declines_only_when_both_hours_drop_to_a_quarter(
        long currentFirst,
        long currentSecond,
        double expectedFirst,
        double expectedSecond,
        bool expected
    )
    {
        Assert.Equal(
            expected,
            ForwardingDeclineManager.MateriallyDropped(
                currentFirst,
                currentSecond,
                expectedFirst,
                expectedSecond
            )
        );
    }
}
