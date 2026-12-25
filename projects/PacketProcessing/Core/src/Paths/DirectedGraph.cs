using System.Collections.Immutable;
using Funcky.Monads;
using static Pulsas.PacketProcessing.Contracts.Paths.IBridgeManager;

namespace Pulsas.PacketProcessing.Core.Paths;

// Simple directed graph. Non-repeaters can start or end a path, never extend one.
public record DirectedGraph(
    ImmutableHashSet<(Guid From, Guid To)> Edges,
    ImmutableHashSet<Guid> Repeaters
)
{
    // A route from one node to another. FirstHops counts the distinct first steps
    // that still reach the destination, not the number of full paths.
    public record Route(Guid From, int Hops, int Alternatives, ImmutableArray<Guid> FirstHops);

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

    // One reverse breadth-first search per destination describes every source with
    // the same distance array. A graph-wide reader keeps the adjacency, queues and
    // distance arrays, so repeated destinations and path lookups never rebuild the
    // graph or allocate an all-pairs matrix.
    public RouteReader Reader() => new(this);

    public ImmutableArray<Route> RoutesTo(Guid destination, CancellationToken cancellationToken) =>
        Reader().RoutesTo(destination, cancellationToken);

    public Option<ImmutableArray<Guid>> Path(
        Guid from,
        Guid to,
        CancellationToken cancellationToken
    ) => Reader().Path(from, to, cancellationToken);

    public class RouteReader
    {
        private readonly ImmutableArray<Guid> nodes;
        private readonly Dictionary<Guid, int> index;
        private readonly int[][] outgoing;
        private readonly int[][] incoming;
        private readonly bool[] transit;
        private readonly int[] distance;
        private readonly int[] next;
        private readonly int[] queue;
        private readonly int[] entry;
        private readonly int[] exit;
        private readonly int[] cursor;
        private readonly int[] stack;
        private readonly int[] childCount;
        private readonly int[] childStart;
        private readonly int[] childList;
        private readonly int[] mark;
        private readonly int[] avoidQueue;
        private readonly int[] blockedDistance;
        private readonly int[] blockedNext;
        private readonly int[] blockedQueue;
        private int generation;
        private int lastRoot = -1;
        private (int Root, int Blocked)? previousPair;

        internal RouteReader(DirectedGraph graph)
        {
            nodes = graph
                .Edges.SelectMany(edge => new[] { edge.From, edge.To })
                .Concat(graph.Repeaters)
                .Distinct()
                .Order()
                .ToImmutableArray();
            index = new(nodes.Length);
            for (var i = 0; i < nodes.Length; i++)
            {
                index[nodes[i]] = i;
            }
            var outgoingLists = nodes.Select(_ => new List<int>()).ToArray();
            var incomingLists = nodes.Select(_ => new List<int>()).ToArray();
            foreach (var edge in graph.Edges)
            {
                var source = index[edge.From];
                var target = index[edge.To];
                outgoingLists[source].Add(target);
                incomingLists[target].Add(source);
            }
            outgoing = [.. outgoingLists.Select(list => list.Order().ToArray())];
            incoming = [.. incomingLists.Select(list => list.Order().ToArray())];
            transit = nodes.Select(graph.Repeaters.Contains).ToArray();
            var count = nodes.Length;
            distance = new int[count];
            next = new int[count];
            queue = new int[count];
            entry = new int[count];
            exit = new int[count];
            cursor = new int[count];
            stack = new int[count];
            childCount = new int[count];
            childStart = new int[count + 1];
            childList = new int[count];
            mark = new int[count];
            avoidQueue = new int[count];
            blockedDistance = new int[count];
            blockedNext = new int[count];
            blockedQueue = new int[count];
        }

        public ImmutableArray<Guid> Nodes => nodes;

        public ImmutableArray<Route> RoutesTo(Guid destination, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = Search(destination);
            if (root < 0)
            {
                return [];
            }
            Tree(root, cancellationToken);
            var routes = ImmutableArray.CreateBuilder<Route>();
            for (var source = 0; source < nodes.Length; source++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (source == root || distance[source] < 0)
                {
                    continue;
                }
                var ambiguous = false;
                foreach (var first in outgoing[source])
                {
                    if (
                        first != root
                        && transit[first]
                        && distance[first] >= 0
                        && IsDescendant(source, first)
                    )
                    {
                        ambiguous = true;
                        break;
                    }
                }
                // The canonical shortest path may return to the source while another
                // route from the same first hop avoids it. Only then pay for the
                // reachability check; a first hop outside the source's subtree has a
                // canonical path that already avoids the source.
                var avoiding = ambiguous ? Reach(root, source, cancellationToken) : 0;
                var firstHops = ImmutableArray.CreateBuilder<Guid>();
                foreach (var first in outgoing[source])
                {
                    if (first == root)
                    {
                        firstHops.Add(nodes[first]);
                        continue;
                    }
                    // A node between the source and the destination must be a repeater.
                    if (!transit[first] || distance[first] < 0)
                    {
                        continue;
                    }
                    if (IsDescendant(source, first) && mark[first] != avoiding)
                    {
                        continue;
                    }
                    firstHops.Add(nodes[first]);
                }
                if (firstHops.Count == 0)
                {
                    continue;
                }
                routes.Add(
                    new(nodes[source], distance[source], firstHops.Count, firstHops.ToImmutable())
                );
            }
            return routes.ToImmutable();
        }

        // The canonical shortest route used for explaining a change. It follows the
        // reverse search tree, whose distances decrease at every step.
        public Option<ImmutableArray<Guid>> Path(
            Guid from,
            Guid to,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (from == to)
            {
                return Option.Some(ImmutableArray.Create<Guid>(from));
            }
            if (Search(to) < 0)
            {
                return Option<ImmutableArray<Guid>>.None;
            }
            return PathFromLastSearch(from);
        }

        // The primary path from a source through the destination served by the last
        // RoutesTo or Path call. Reading it from the retained search tree avoids
        // another breadth-first search for every explained pair.
        public Option<ImmutableArray<Guid>> PathFromLastSearch(Guid from)
        {
            if (lastRoot < 0 || !index.TryGetValue(from, out var start))
            {
                return Option<ImmutableArray<Guid>>.None;
            }
            if (distance[start] < 0)
            {
                return Option<ImmutableArray<Guid>>.None;
            }
            var path = ImmutableArray.CreateBuilder<Guid>();
            path.Add(from);
            var current = start;
            while (current != lastRoot)
            {
                current = next[current];
                if (current < 0)
                {
                    return Option<ImmutableArray<Guid>>.None;
                }
                path.Add(nodes[current]);
            }
            return Option.Some(path.ToImmutable());
        }

        // A route from one node to the destination that does not use the blocked
        // source as an intermediate. A lost non-primary first hop can otherwise
        // return through the source, which would turn the explanation into a cycle.
        public Option<ImmutableArray<Guid>> PathAvoiding(
            Guid from,
            Guid to,
            Guid blocked,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (from == to)
            {
                return Option.Some(ImmutableArray.Create<Guid>(from));
            }
            if (!index.TryGetValue(to, out var root))
            {
                return Option<ImmutableArray<Guid>>.None;
            }
            var blockedIndex = index.TryGetValue(blocked, out var found) ? found : -1;
            // All lost first hops for a pair share the same source-blocked tree.
            if (previousPair != (root, blockedIndex))
            {
                previousPair = null;
                SearchAvoiding(root, blockedIndex, cancellationToken);
                previousPair = (root, blockedIndex);
            }
            if (!index.TryGetValue(from, out var start) || blockedDistance[start] < 0)
            {
                return Option<ImmutableArray<Guid>>.None;
            }
            var path = ImmutableArray.CreateBuilder<Guid>();
            path.Add(from);
            var current = start;
            while (current != root)
            {
                current = blockedNext[current];
                if (current < 0)
                {
                    return Option<ImmutableArray<Guid>>.None;
                }
                path.Add(nodes[current]);
            }
            return Option.Some(path.ToImmutable());
        }

        private void SearchAvoiding(int root, int blockedIndex, CancellationToken cancellationToken)
        {
            Array.Fill(blockedDistance, -1);
            Array.Fill(blockedNext, -1);
            blockedDistance[root] = 0;
            blockedQueue[0] = root;
            var count = 1;
            for (var i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var node = blockedQueue[i];
                if (node != root && !transit[node])
                {
                    continue;
                }
                foreach (var previous in incoming[node])
                {
                    if (previous == blockedIndex || blockedDistance[previous] >= 0)
                    {
                        continue;
                    }
                    blockedDistance[previous] = blockedDistance[node] + 1;
                    blockedNext[previous] = node;
                    blockedQueue[count++] = previous;
                }
            }
        }

        private int Search(Guid destination)
        {
            if (!index.TryGetValue(destination, out var root))
            {
                lastRoot = -1;
                return -1;
            }
            lastRoot = root;
            Array.Fill(distance, -1);
            Array.Fill(next, -1);
            var count = 1;
            distance[root] = 0;
            queue[0] = root;
            for (var i = 0; i < count; i++)
            {
                var node = queue[i];
                // Only the destination may end a path; every other node in the middle
                // has to be a repeater.
                if (node != root && !transit[node])
                {
                    continue;
                }
                foreach (var previous in incoming[node])
                {
                    if (distance[previous] >= 0)
                    {
                        continue;
                    }
                    distance[previous] = distance[node] + 1;
                    next[previous] = node;
                    queue[count++] = previous;
                }
            }
            return root;
        }

        private void Tree(int root, CancellationToken cancellationToken)
        {
            Array.Clear(childCount);
            for (var node = 0; node < nodes.Length; node++)
            {
                if (next[node] >= 0)
                {
                    childCount[next[node]]++;
                }
            }
            var total = 0;
            for (var node = 0; node < nodes.Length; node++)
            {
                childStart[node] = total;
                total += childCount[node];
            }
            childStart[nodes.Length] = total;
            for (var node = 0; node < nodes.Length; node++)
            {
                cursor[node] = childStart[node];
            }
            for (var node = 0; node < nodes.Length; node++)
            {
                if (next[node] >= 0)
                {
                    childList[cursor[next[node]]++] = node;
                }
            }
            for (var node = 0; node < nodes.Length; node++)
            {
                cursor[node] = childStart[node];
            }
            var time = 0;
            stack[0] = root;
            entry[root] = time++;
            var top = 0;
            while (top >= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var node = stack[top];
                if (cursor[node] < childStart[node + 1])
                {
                    var child = childList[cursor[node]++];
                    entry[child] = time++;
                    stack[++top] = child;
                    continue;
                }
                exit[node] = time;
                top--;
            }
        }

        private bool IsDescendant(int ancestor, int node) =>
            entry[ancestor] <= entry[node] && entry[node] < exit[ancestor];

        // Marks nodes that can reach the destination with the source blocked, so a
        // first hop whose canonical path returns to the source still counts when a
        // different route avoids it.
        private int Reach(int root, int blocked, CancellationToken cancellationToken)
        {
            generation++;
            if (generation == int.MaxValue)
            {
                Array.Clear(mark);
                generation = 1;
            }
            mark[root] = generation;
            var count = 1;
            avoidQueue[0] = root;
            for (var i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var node = avoidQueue[i];
                if (node != root && !transit[node])
                {
                    continue;
                }
                foreach (var previous in incoming[node])
                {
                    if (previous == blocked || mark[previous] == generation)
                    {
                        continue;
                    }
                    mark[previous] = generation;
                    avoidQueue[count++] = previous;
                }
            }
            return generation;
        }
    }
}
