using System.Collections.Immutable;
using static Pulsas.PacketProcessing.Contracts.Paths.IBridgeManager;

namespace Pulsas.PacketProcessing.Core.Paths;

// Simple directed graph. Non-repeaters can start or end a path, never extend one.
public record DirectedGraph(
    ImmutableHashSet<(Guid From, Guid To)> Edges,
    ImmutableHashSet<Guid> Repeaters
)
{
    public ImmutableDictionary<Guid, Impact> Measure(CancellationToken cancellationToken)
    {
        var nodes = Edges.SelectMany(e => new[] { e.From, e.To }).Distinct().Order().ToArray();
        var index = nodes.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        var n = nodes.Length;
        var transit = nodes.Select(Repeaters.Contains).ToArray();
        var links = Edges.ToLookup(e => e.From, e => index[e.To]);
        var next = nodes.Select(id => links[id].ToArray()).ToArray();
        var queue = new int[n];
        var distance = new int[n];
        var alternative = new int[n];
        var paths = new double[n];
        var dependency = new double[n];
        var centrality = new double[n];
        var lost = new long[n];
        var detours = new long[n];
        for (var start = 0; start < n; start++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Array.Clear(paths);
            Array.Clear(dependency);
            paths[start] = 1;
            var count = Search(start, -1, distance);
            // Brandes dependencies in reverse BFS order; divide credit among equal shortest paths.
            for (var i = count - 1; i > 0; i--)
            {
                var v = queue[i];
                if (!transit[v])
                {
                    continue;
                }
                foreach (var w in next[v])
                {
                    if (distance[w] == distance[v] + 1)
                    {
                        dependency[v] += paths[v] / paths[w] * (1 + dependency[w]);
                    }
                }
                centrality[v] += dependency[v];
            }
            for (var removed = 0; removed < n; removed++)
            {
                if (dependency[removed] == 0)
                {
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                Search(start, removed, alternative);
                for (var end = 0; end < n; end++)
                {
                    if (end == removed || distance[end] < 0)
                    {
                        continue;
                    }
                    if (alternative[end] < 0)
                    {
                        lost[removed]++;
                    }
                    else if (alternative[end] > distance[end])
                    {
                        detours[removed]++;
                    }
                }
            }
        }
        var denominator = (double)(n - 1) * (n - 2);
        return Enumerable
            .Range(0, n)
            .Where(i => transit[i])
            .ToImmutableDictionary(
                i => nodes[i],
                i => new Impact(n < 3 ? 0 : centrality[i] / denominator, lost[i], detours[i])
            );

        int Search(int source, int omit, int[] depth)
        {
            Array.Fill(depth, -1);
            depth[source] = 0;
            queue[0] = source;
            var count = 1;
            for (var i = 0; i < count; i++)
            {
                var v = queue[i];
                if (v != source && !transit[v])
                {
                    continue;
                }
                foreach (var w in next[v])
                {
                    if (w == omit)
                    {
                        continue;
                    }
                    if (depth[w] < 0)
                    {
                        depth[w] = depth[v] + 1;
                        queue[count++] = w;
                    }
                    if (omit < 0 && depth[w] == depth[v] + 1)
                    {
                        paths[w] += paths[v];
                    }
                }
            }
            return count;
        }
    }
}
