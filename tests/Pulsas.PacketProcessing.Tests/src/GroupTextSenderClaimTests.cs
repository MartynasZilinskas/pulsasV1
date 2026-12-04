using Pulsas.PacketProcessing.Core.Chat;
using Xunit;

namespace Pulsas.PacketProcessing.Tests;

public class GroupTextSenderClaimTests
{
    [Theory]
    [InlineData("Ąžuolas: Good Morning, Kaunas!", "Ąžuolas")]
    [InlineData("Živilė Jonaitė: Meet at 10:30: usual place", "Živilė Jonaitė")]
    [InlineData("Greetings", null)]
    [InlineData("https://example.test: hello", null)]
    [InlineData(": hi", null)]
    [InlineData("Rūta : hi", null)]
    [InlineData(" Rūta: hi", null)]
    [InlineData("Rūta:hi", null)]
    [InlineData("Rūta: \t", null)]
    [InlineData("Rū\nta: hi", null)]
    public void Reads_only_a_clear_convention_prefix(string message, string? expected) =>
        Assert.Equal(expected, GroupTextSenderClaim.Read(message));
}
