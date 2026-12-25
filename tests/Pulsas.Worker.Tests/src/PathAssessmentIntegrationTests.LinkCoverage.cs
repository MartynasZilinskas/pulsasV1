using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Cryptography;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.Persistence;
using Pulsas.Persistence.Analytics;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Network_health_uses_only_complete_link_hours_within_policy_and_retention()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        await using var database = await databases.CreateAsync(token);
        await SeedRegionAsync(database, token);
        static Instant Hour(int hour) => Instant.FromUtc(2026, 11, 12, hour, 0);
        var half = Duration.FromMinutes(30);
        const int Minimum = 2;
        using var observer = AdvertSigningKey.Generate();
        await ReceiveAndProcessAsync(
            database,
            observer,
            PacketCodec.Encode(PacketCodec.Create(RouteType.Direct, PacketType.Request, [1])),
            (Hour(16) + Duration.FromMinutes(5)).ToDateTimeOffset(),
            token
        );
        await using var db = database.CreateDbContext();
        // 12 pruned, 13 missing, 14 unfinished, 15 different policy, 16 late reception.
        foreach (var hour in new[] { 18, 17, 16, 15, 14, 12, 11, 10 })
        {
            var summary = CompletedTrafficHour(Hour(hour), hour == 15 ? 3 : Minimum);
            if (hour == 14)
            {
                summary.LinksCompletedAt = null;
            }
            db.TrafficHours.Add(summary);
        }
        db.TrafficPruningHours.Add(new() { Start = Hour(12) });
        await db.SaveChangesAsync(token);

        Assert.Null(db.HistoryStart);
        Assert.Equal<Instant>(
            [Hour(11), Hour(17)],
            await TrafficCoverage
                .LinkHours(db, Hour(10) + half, Hour(18) + half, Minimum)
                .ToArrayAsync(token)
        );
        Assert.Equal<Instant>(
            [Hour(10)],
            await TrafficCoverage.LinkHours(db, Hour(10), Hour(11), Minimum).ToArrayAsync(token)
        );
        Assert.Equal<Instant>(
            [Hour(15)],
            await TrafficCoverage.LinkHours(db, Hour(10), Hour(19), 3).ToArrayAsync(token)
        );

        // The retained-detail cutoff, unlike a Worker window, can split an hour.
        var options = TrackingDatabase
            .Configure(new DbContextOptionsBuilder<TrackingDbContext>(), database.ConnectionString)
            .Options;
        foreach (var cutoff in new[] { Hour(11), Hour(11) + half })
        {
            var history = new PacketHistory(
                new FixedAssessmentClock(cutoff + Duration.FromHours(1)),
                new HistoryRetention("01:00:00")
            );
            await using var scoped = new TrackingDbContext(options, history);
            Assert.Equal(cutoff, scoped.HistoryStart);
            Instant[] expected =
                cutoff == Hour(11) ? [Hour(11), Hour(17), Hour(18)] : [Hour(17), Hour(18)];
            Assert.Equal(
                expected,
                await TrafficCoverage
                    .LinkHours(scoped, Hour(10), Hour(19), Minimum)
                    .ToArrayAsync(token)
            );
        }
    }
}
