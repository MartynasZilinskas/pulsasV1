using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.PacketProcessing.Contracts.Reports;
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.PacketProcessing.Core.Interpretation;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Paths;
using Pulsas.TrafficGenerator;
using Xunit;
using static Pulsas.PacketProcessing.Contracts.Ingestion.IReportIngestionManager;

namespace Pulsas.Worker.Tests;

// Bounded disposable-PostgreSQL regression plus an opt-in growth measurement for PULSAS-160.
// The opt-in run uses PULSAS_PATH_GROWTH_MEASURE=<receptions>, e.g. 1000,
// 10000 or 100000; the bounded test runs with the disposable PostgreSQL suite.
public partial class PathAssessmentIntegrationTests
{
    private const string MeasurementHook = "PULSAS_PATH_GROWTH_MEASURE";

    [PgmqFact]
    public async Task Path_assessment_growth_measurement()
    {
        if (Environment.GetEnvironmentVariable(MeasurementHook) is not { } wanted)
        {
            return;
        }
        var target = int.Parse(wanted, CultureInfo.InvariantCulture);
        var output = Environment.GetEnvironmentVariable("PULSAS_PATH_GROWTH_OUT");
        if (output is not null)
        {
            await File.WriteAllTextAsync(output, string.Empty);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromHours(4));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);

        const int hopCount = 15;
        const int targetsPerRound = 1000;
        using var advertiser = AdvertSigningKey.Generate();
        var hops = new AdvertSigningKey[hopCount];
        var used = new HashSet<byte> { advertiser.PublicKey[0] };
        for (var i = 0; i < hopCount; i++)
        {
            hops[i] = MeasurementKey(used);
            used.Add(hops[i].PublicKey[0]);
        }
        var observer = AdvertSigningKey.Generate();
        used.Add(observer.PublicKey[0]);
        var observerHex = Convert.ToHexStringLower(observer.PublicKey.AsSpan());
        var at = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var sequence = 0;

        var registrationIds = new List<Guid>();
        try
        {
            await using (var db = database.CreateDbContext())
            {
                foreach (var identity in hops.Append(advertiser))
                {
                    var snapshot = NextAt();
                    await using var transaction = await db.Database.BeginTransactionAsync(token);
                    var id = await MeasurementIngestAsync(
                        database,
                        db,
                        observer,
                        observerHex,
                        MeasurementAdvert(identity, snapshot, "register", []),
                        snapshot,
                        token
                    );
                    registrationIds.Add(id);
                    await MeasurementAssessAsync(db, id, token);
                    await transaction.CommitAsync(token);
                    db.ChangeTracker.Clear();
                }
            }

            var receptions = registrationIds.Count;
            var rounds = 0;
            var lastRoundDurations = new List<double>();
            var totalTextBytes = await SumTextBytesAsync(database, registrationIds, token);
            while (receptions < target)
            {
                var evidence = new List<(byte[] Raw, DateTimeOffset At)>();
                void Add(AdvertSigningKey key, string name, byte[] path)
                {
                    var snapshot = NextAt();
                    evidence.Add((MeasurementAdvert(key, snapshot, name, path), snapshot));
                }
                Add(advertiser, $"{rounds}-0", [hops[0].PublicKey[0]]);
                for (var i = 0; i < hopCount - 1; i++)
                {
                    Add(hops[i], $"{rounds}-{i + 1}", [hops[i + 1].PublicKey[0]]);
                }
                Add(hops[^1], $"{rounds}-{hopCount}", []);
                var path = hops.Select(h => h.PublicKey[0]).ToArray();
                for (var i = 0; i < targetsPerRound && receptions < target; i++)
                {
                    Add(advertiser, $"{rounds}-t{i}", path);
                }

                var durations = new List<double>();
                var roundIds = new List<Guid>();
                await using var db = database.CreateDbContext();
                for (var start = 0; start < evidence.Count; start += 100)
                {
                    var batch = evidence.Skip(start).Take(100).ToArray();
                    await using var transaction = await db.Database.BeginTransactionAsync(token);
                    foreach (var item in batch)
                    {
                        var id = await MeasurementIngestAsync(
                            database,
                            db,
                            observer,
                            observerHex,
                            item.Raw,
                            item.At,
                            token
                        );
                        roundIds.Add(id);
                        var watch = Stopwatch.GetTimestamp();
                        await MeasurementAssessAsync(db, id, token);
                        durations.Add(Stopwatch.GetElapsedTime(watch).TotalMilliseconds);
                        receptions++;
                        db.ChangeTracker.Clear();
                    }
                    await transaction.CommitAsync(token);
                }
                rounds++;
                lastRoundDurations = durations;
                var roundTextBytes = await SumTextBytesAsync(database, roundIds, token);
                totalTextBytes += roundTextBytes;
                var roundLine =
                    $"round {rounds}: receptions {receptions}, assessments {roundIds.Count}, "
                    + $"round p50 {Percentile(lastRoundDurations, 0.5):F2} ms, "
                    + $"p95 {Percentile(lastRoundDurations, 0.95):F2} ms, "
                    + $"max {lastRoundDurations.Max():F2} ms, "
                    + $"round text bytes {roundTextBytes}, total assessment text bytes {totalTextBytes}";
                await WriteAsync(roundLine);
            }

            await using var report = database.CreateDbContext();
            var lastRound = await report
                .ReceptionPathAssessments.OrderByDescending(a => a.AssessedAt)
                .Select(a => a.Result)
                .FirstAsync(token);
            using var document = System.Text.Json.JsonDocument.Parse(lastRound);
            var lastShape = SummaryHops(document.RootElement);
            var assessmentSizes = await report
                .ReceptionPathAssessments.Select(a =>
                    (long)
                        AssessmentSnapshotText.ByteLength(
                            AssessmentSnapshotText.FromJsonb(a.Result)
                        )
                )
                .ToArrayAsync(token);
            var measuredTotal = assessmentSizes.Sum();
            Assert.Equal(totalTextBytes, measuredTotal);
            Assert.True(
                assessmentSizes.Max() < 16 * 1024,
                $"Assessment text reached {assessmentSizes.Max()} bytes."
            );
            var finalLine =
                $"MEASURE receptions={receptions} rounds={rounds} "
                + $"assessmentTextMin={assessmentSizes.Min()} assessmentTextP50={Percentile(assessmentSizes.Select(x => (double)x), 0.5):F0} "
                + $"assessmentTextP95={Percentile(assessmentSizes.Select(x => (double)x), 0.95):F0} assessmentTextMax={assessmentSizes.Max()} "
                + $"totalAssessmentTextBytes={totalTextBytes} lastRoundP50={Percentile(lastRoundDurations, 0.5):F2} "
                + $"lastRoundP95={Percentile(lastRoundDurations, 0.95):F2} lastRoundMax={lastRoundDurations.Max():F2} "
                + $"lastHopCount={lastShape.Hops} lastCandidateCount={lastShape.Candidates}";
            await WriteAsync(finalLine);
        }
        finally
        {
            foreach (var key in hops)
            {
                key.Dispose();
            }
            observer.Dispose();
        }

        DateTimeOffset NextAt()
        {
            sequence++;
            return at.AddSeconds(sequence);
        }

        async Task WriteAsync(string line)
        {
            if (output is not null)
            {
                await File.AppendAllTextAsync(output, line + Environment.NewLine);
            }
            else
            {
                Console.WriteLine(line);
            }
        }
    }

    private static async Task<long> SumTextBytesAsync(
        TestDatabase database,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken
    )
    {
        await using var db = database.CreateDbContext();
        return await db
            .ReceptionPathAssessments.Where(a => ids.Contains(a.ReceptionId))
            .SumAsync(
                a =>
                    (long)
                        AssessmentSnapshotText.ByteLength(
                            AssessmentSnapshotText.FromJsonb(a.Result)
                        ),
                cancellationToken
            );
    }

    private static (int Hops, int Candidates) SummaryHops(System.Text.Json.JsonElement root)
    {
        var summary = root.TryGetProperty("Summary", out var compact) ? compact : root;
        if (!summary.TryGetProperty("Hops", out var hops))
        {
            return (0, 0);
        }
        return (
            hops.GetArrayLength(),
            hops.EnumerateArray().Sum(hop => hop.GetProperty("Candidates").GetArrayLength())
        );
    }

    private static double Percentile(IEnumerable<double> values, double percentile)
    {
        var ordered = values.Order().ToArray();
        if (ordered.Length == 0)
        {
            return 0;
        }
        return ordered[Math.Min(ordered.Length - 1, (int)(ordered.Length * percentile))];
    }

    private static AdvertSigningKey MeasurementKey(HashSet<byte> used)
    {
        while (true)
        {
            var key = AdvertSigningKey.Generate();
            if (!used.Contains(key.PublicKey[0]))
            {
                return key;
            }
            key.Dispose();
        }
    }

    private static byte[] MeasurementAdvert(
        AdvertSigningKey key,
        DateTimeOffset at,
        string name,
        byte[] path
    ) =>
        AdvertAppDataCodec
            .Encode(new(NodeRole.Repeater, Name: $"measure-{name}"))
            .SelectLeft(error => error.ToString())
            .Select(appData =>
                AdvertCodec.CreateSigned(key, checked((uint)at.ToUnixTimeSeconds()), appData)
            )
            .SelectMany(advert => AdvertCodec.Encode(advert).SelectLeft(error => error.ToString()))
            .Select(payload =>
                PacketCodec.Encode(
                    PacketCodec.Create(RouteType.Flood, PacketType.Advert, payload, path, 1)
                )
            )
            .Match(
                left: error => throw new InvalidOperationException(error),
                right: bytes => bytes
            );

    private static async Task<Guid> MeasurementIngestAsync(
        TestDatabase database,
        TrackingDbContext db,
        AdvertSigningKey observer,
        string observerHex,
        byte[] raw,
        DateTimeOffset at,
        CancellationToken cancellationToken
    )
    {
        var receptionId = Guid.CreateVersion7();
        var result = await new ReportIngestionManager(db, SystemClock.Instance).IngestReportAsync(
            new(
                receptionId,
                "ws://synthetic.invalid/mqtt",
                new(
                    ImmutableArray.Create(
                        ObserverReports.Packet(
                            new(observerHex, "synthetic"),
                            Convert.ToHexStringLower(raw),
                            at
                        )
                    ),
                    new ReportContext("mqtt", "TST", observerHex, at)
                )
            ),
            cancellationToken
        );
        result.Match(
            left: error =>
                throw new InvalidOperationException(
                    error switch
                    {
                        IngestReportError.InvalidReport invalid => invalid.Cause.ToString(),
                        IngestReportError.UnknownRegion => "unknown region",
                        _ => "concurrent creation",
                    }
                ),
            right: _ => true
        );
        return receptionId;
    }

    private static async Task MeasurementAssessAsync(
        TrackingDbContext db,
        Guid receptionId,
        CancellationToken cancellationToken
    )
    {
        var reception = await db
            .MeshPacketReceptions.Include(row => row.Observer)
            .Include(row => row.Packet)
                .ThenInclude(packet => packet!.Content)
            .SingleAsync(row => row.Id == receptionId, cancellationToken);
        var content = reception.Packet!.Content;
        var pending = content.PayloadFacts is null;
        new PacketPayloadManager(SystemClock.Instance).Interpret(content, cancellationToken);
        Assert.Null(content.AdvertRejection);
        if (pending)
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        var node = await new AdvertNodeManager(db, SystemClock.Instance).ProcessStoredAdvertAsync(
            receptionId,
            cancellationToken
        );
        Assert.True(node.Match(left: _ => false, right: _ => true));
        var assessed = await new PathAssessmentManager(
            db,
            SystemClock.Instance,
            new(1)
        ).AssessReceptionAsync(new(receptionId), cancellationToken);
        Assert.True(assessed.Match(left: _ => false, right: _ => true));
    }

    [PgmqFact]
    public async Task Path_assessment_text_stays_bounded_while_support_grows()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        database.Policy = new(1);
        await SeedRegionAsync(database, token);
        using var advertiser = AdvertSigningKey.Generate();
        using var first = GenerateExcludingPrefix(advertiser.PublicKey[0]);
        using var second = GenerateExcludingPrefix(advertiser.PublicKey[0], first.PublicKey[0]);
        using var observer = GenerateExcludingPrefix(
            advertiser.PublicKey[0],
            first.PublicKey[0],
            second.PublicKey[0]
        );
        var observerHex = Convert.ToHexStringLower(observer.PublicKey.AsSpan());
        var at = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var sequence = 0;
        DateTimeOffset NextAt() => at.AddSeconds(++sequence);

        async Task<Guid> IngestAsync(byte[] raw, DateTimeOffset stamp)
        {
            await using var db = database.CreateDbContext();
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var id = await MeasurementIngestAsync(
                database,
                db,
                observer,
                observerHex,
                raw,
                stamp,
                token
            );
            await MeasurementAssessAsync(db, id, token);
            await transaction.CommitAsync(token);
            return id;
        }

        foreach (
            var (key, name) in new[]
            {
                (first, "first"),
                (second, "second"),
                (advertiser, "advertiser"),
            }
        )
        {
            var stamp = NextAt();
            await IngestAsync(MeasurementAdvert(key, stamp, name, []), stamp);
        }

        async Task AddEvidenceAsync(int count)
        {
            await using var db = database.CreateDbContext();
            for (var start = 0; start < count; start += 32)
            {
                await using var transaction = await db.Database.BeginTransactionAsync(token);
                for (var i = start; i < Math.Min(start + 32, count); i++)
                {
                    var firstAt = NextAt();
                    var firstId = await MeasurementIngestAsync(
                        database,
                        db,
                        observer,
                        observerHex,
                        MeasurementAdvert(advertiser, firstAt, "edge", [first.PublicKey[0]]),
                        firstAt,
                        token
                    );
                    await MeasurementAssessAsync(db, firstId, token);
                    db.ChangeTracker.Clear();
                    var secondAt = NextAt();
                    var secondId = await MeasurementIngestAsync(
                        database,
                        db,
                        observer,
                        observerHex,
                        MeasurementAdvert(first, secondAt, "edge", [second.PublicKey[0]]),
                        secondAt,
                        token
                    );
                    await MeasurementAssessAsync(db, secondId, token);
                    db.ChangeTracker.Clear();
                }
                await transaction.CommitAsync(token);
            }
        }

        async Task<(int TextBytes, int Supports, string Path)> ProbeAsync()
        {
            var stamp = NextAt();
            var id = await IngestAsync(
                MeasurementAdvert(
                    advertiser,
                    stamp,
                    "target",
                    [first.PublicKey[0], second.PublicKey[0]]
                ),
                stamp
            );
            var text = await ReadSnapshotTextAsync(database, id, token);
            using var document = System.Text.Json.JsonDocument.Parse(text);
            var hops = document
                .RootElement.GetProperty("Summary")
                .GetProperty("Hops")
                .EnumerateArray()
                .ToArray();
            var supports = hops.Sum(hop =>
                hop.GetProperty("Candidates")
                    .EnumerateArray()
                    .Sum(candidate => candidate.GetProperty("SupportCount").GetInt32())
            );
            var path = string.Join(
                ",",
                hops.Select(hop =>
                    hop.GetProperty("Candidates")
                        .EnumerateArray()
                        .Single()
                        .GetProperty("PublicKey")
                        .GetString()
                )
            );
            return (System.Text.Encoding.UTF8.GetByteCount(text), supports, path);
        }

        await AddEvidenceAsync(64);
        var small = await ProbeAsync();
        await AddEvidenceAsync(512 - 64);
        var large = await ProbeAsync();

        Assert.Equal(small.Path, large.Path);
        Assert.True(
            large.Supports > small.Supports,
            $"Support did not grow: {small.Supports} to {large.Supports}."
        );
        Assert.True(
            large.TextBytes - small.TextBytes < 512,
            $"Assessment text grew from {small.TextBytes} to {large.TextBytes} bytes."
        );
        Assert.True(
            large.TextBytes < 8 * 1024,
            $"Assessment text stayed at {large.TextBytes} bytes."
        );
    }
}
