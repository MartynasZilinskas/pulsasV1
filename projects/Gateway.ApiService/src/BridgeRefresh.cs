using System.Collections.Concurrent;
using System.Collections.Immutable;
using Funcky.Monads;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Core.Paths;
using static Pulsas.PacketProcessing.Contracts.Paths.IBridgeManager;

namespace Pulsas.Gateway.ApiService;

// Coalesce cold requests by period; never run graph traversal on a request thread.
internal class BridgeRefresh(
    PathEvidenceManager evidence,
    NodeLifecyclePolicy lifecycle,
    HistoryRetention retention,
    IClock clock,
    ILogger<BridgeRefresh> logger
) : BackgroundService, IBridgeManager
{
    private record Snapshot(
        long Revision,
        Report Report,
        ImmutableDictionary<Guid, Impact> Impacts
    );

    private readonly ConcurrentDictionary<Window, Snapshot> results = new();
    private readonly ConcurrentDictionary<Window, Instant> due = new();
    private readonly SemaphoreSlim wake = new(0);

    public async Task<Option<Report>> ReadAsync(
        Selection selection,
        CancellationToken cancellationToken
    )
    {
        var period = selection.Period;
        if (results.TryGetValue(period, out var snapshot))
        {
            if (snapshot.Revision == await evidence.RevisionAsync(cancellationToken))
            {
                return Option.Some(
                    snapshot.Report with
                    {
                        Result = Option.FromNullable(
                            snapshot.Impacts.GetValueOrDefault(selection.NodeId)
                        ),
                    }
                );
            }
            if (results.TryRemove(new KeyValuePair<Window, Snapshot>(period, snapshot)))
            {
                due[period] = Instant.MinValue;
                wake.Release();
            }
        }
        else if (due.TryAdd(period, Instant.MinValue))
        {
            wake.Release();
        }
        return default;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await wake.WaitAsync(TimeSpan.FromMinutes(1), stoppingToken);
            foreach (var (period, next) in due)
            {
                var now = clock.GetCurrentInstant();
                if (next > now)
                {
                    continue;
                }
                try
                {
                    var days = period switch
                    {
                        Window.Day => 1,
                        Window.Week => 7,
                        Window.Month => 30,
                        _ => throw new InvalidOperationException(),
                    };
                    var from = now - Duration.Min(Duration.FromDays(days), retention.Detail);
                    var (graph, revision) = await evidence.ReadGraphAsync(
                        from,
                        now,
                        lifecycle,
                        stoppingToken
                    );
                    var scores = graph.Measure(stoppingToken);
                    var completed = clock.GetCurrentInstant();
                    var nodes = graph
                        .Edges.SelectMany(e => new[] { e.From, e.To })
                        .Distinct()
                        .Count();
                    due[period] = completed + Duration.FromMinutes(20);
                    results[period] = new(
                        revision,
                        new(from, now, completed, nodes, graph.Edges.Count, default),
                        scores
                    );
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(
                        "Bridge refresh for {Period} failed: {ErrorType}. Retrying next minute.",
                        period,
                        error.GetType().Name
                    );
                    due[period] = clock.GetCurrentInstant() + Duration.FromMinutes(1);
                }
            }
        }
    }
}
