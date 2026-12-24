using Pulsas.PacketProcessing.Core.Paths;
using Xunit;

namespace Pulsas.PacketProcessing.Tests;

public class DirectedGraphTests
{
    [Fact]
    public void Directed_paths_distinguish_split_longer_bypass_equal_split_credit_and_listener_shortcuts()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var d = Guid.NewGuid();
        var e = Guid.NewGuid();
        var chain = new DirectedGraph([(a, b), (b, c)], [b, c]);
        var scores = chain.Measure(CancellationToken.None);
        Assert.Equal(0.5, scores[b].Score);
        Assert.Equal(1, scores[b].LostPairs);
        Assert.Equal(0, scores[c].Score);
        Assert.False(scores.ContainsKey(a));
        var listener = chain with { Edges = [.. chain.Edges, (a, d), (d, c)] };
        var split = listener.Measure(CancellationToken.None)[b];
        Assert.Equal(1, split.LostPairs);
        var diamond = listener with { Repeaters = [b, c, d] };
        var equal = diamond.Measure(CancellationToken.None)[b];
        Assert.Equal(1d / 12, equal.Score, 10);
        Assert.Equal(0, equal.LostPairs);
        Assert.Equal(0, equal.DetourPairs);
        var longer = new DirectedGraph([(a, b), (b, c), (a, d), (d, e), (e, c)], [b, c, d, e]);
        var bypass = longer.Measure(CancellationToken.None)[b];
        Assert.Equal(0, bypass.LostPairs);
        Assert.Equal(1, bypass.DetourPairs);
        Assert.Equal(1d / 12, bypass.Score, 10);
    }
}
