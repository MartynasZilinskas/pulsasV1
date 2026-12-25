using Pulsas.PacketProcessing.Core.Analytics;
using Xunit;

namespace Pulsas.PacketProcessing.Tests;

public class ResolutionDeclineDecisionTests
{
    [Theory]
    [InlineData(50, 80, 80, 80, false)]
    [InlineData(50, 50, 80, 80, true)]
    [InlineData(60, 60, 80, 80, true)]
    [InlineData(61, 60, 80, 80, false)]
    [InlineData(60, 61, 80, 80, false)]
    [InlineData(30, 60, 50, 80, true)]
    [InlineData(31, 60, 50, 80, false)]
    public void Resolution_must_drop_twenty_percentage_points_in_each_hour(
        int first,
        int second,
        int usualFirst,
        int usualSecond,
        bool expected
    )
    {
        Assert.Equal(
            expected,
            ResolutionDeclineManager.MateriallyDropped(
                first / 100m,
                second / 100m,
                usualFirst / 100m,
                usualSecond / 100m
            )
        );
    }

    [Theory]
    [InlineData(25, 40, false)]
    [InlineData(40, 25, false)]
    [InlineData(29, 30, false)]
    [InlineData(30, 29, false)]
    [InlineData(30, 30, true)]
    public void Both_hours_need_thirty_eligible_hops(long first, long second, bool expected)
    {
        Assert.Equal(expected, ResolutionDeclineManager.MeetsEligibility(first, second));
    }
}
