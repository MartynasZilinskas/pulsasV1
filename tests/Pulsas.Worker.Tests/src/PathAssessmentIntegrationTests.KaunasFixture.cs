using System.Text.Json;
using Microsoft.Extensions.Options;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.TrafficGenerator;
using Pulsas.Worker.ApiService.Delivery;
using Xunit;

namespace Pulsas.Worker.Tests;

public partial class PathAssessmentIntegrationTests
{
    [PgmqFact]
    public async Task Kaunas_fixture_resolves_two_hops_using_previous_committed_evidence()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        await using var database = await TestDatabase.CreateAsync(token);
        await SeedRegionAsync(database, token);
        using var fixture = new KaunasFixture();
        var observer = Assert.Single(ObserverReports.CreateObservers(1, token));
        var at = DateTimeOffset.UtcNow;
        var random = new Random(42);
        var bootstrap = fixture.CreateRound(at, random).SelectMany(group => group).ToArray();
        var prefixes = bootstrap
            .Select(Decode)
            .Where(item => item.Path.Length == 0)
            .ToDictionary(item => item.Name, item => item.Prefix);
        var b = prefixes["LT-KM Panerys C14A 🦗"];
        var c = prefixes["LT-KM Vilijampolė FF"];

        Guid evidenceId = default;
        foreach (var raw in bootstrap)
        {
            var id = await SubmitAsync(raw, at);
            var report = Decode(raw);
            if (report.Prefix == b && report.Path == c)
            {
                evidenceId = id;
            }
        }
        Assert.NotEqual(Guid.Empty, evidenceId);

        var next = at.AddSeconds(1);
        var target = Assert.Single(
            fixture.CreateRound(next, random).SelectMany(group => group),
            raw =>
            {
                var report = Decode(raw);
                return report.Name == "LT-KM ROOT ED" && report.Path == b + c;
            }
        );
        var targetId = await SubmitAsync(target, next);
        using var assessment = await ReadAssessmentAsync(database, targetId, token);
        var result = assessment.RootElement;
        Assert.Equal("FloodHistory", result.GetProperty("PathKind").GetString());
        Assert.Equal("Resolved", result.GetProperty("Status").GetString());
        var hops = result.GetProperty("Hops");
        Assert.Equal(2, hops.GetArrayLength());
        AssertHop(hops[0], b, "Outgoing");
        AssertHop(hops[1], c, "Incoming");

        async Task<Guid> SubmitAsync(string raw, DateTimeOffset heardAt)
        {
            var id = Guid.CreateVersion7();
            await new ReportReceiver(database, Options.Create(database.Options)).ReceiveReportAsync(
                new(
                    id,
                    [.. ObserverReports.Packet(observer, raw, heardAt)],
                    $"meshcore/TST/{observer.PublicKey}/packets",
                    "ws://synthetic.invalid/mqtt",
                    heardAt
                ),
                token
            );
            await using var db = database.CreateDbContext();
            var processor = CreateProcessor(database, db);
            Assert.True(await processor.ProcessNextAsync(database.Options.IngestionQueue, token));
            Assert.True(await processor.ProcessNextAsync(database.Options.ContentQueue, token));
            return id;
        }

        void AssertHop(JsonElement hop, string expected, string side)
        {
            Assert.Equal("Resolved", hop.GetProperty("Outcome").GetString());
            var winner = Assert.Single(hop.GetProperty("Candidates").EnumerateArray(), candidate =>
                candidate.GetProperty("Selected").GetBoolean()
            );
            var key = winner.GetProperty("PublicKey").GetString();
            Assert.StartsWith(expected, key);
            Assert.Contains(winner.GetProperty("Supports").EnumerateArray(), support =>
                support.GetProperty("Side").GetString() == side
                && support.GetProperty("Basis").GetString() == "AdvertToUniqueFirstForwarder"
                && support.GetProperty("Count").GetInt32() > 0
                && (
                    side == "Outgoing"
                        ? support.GetProperty("FromKey").GetString() == key
                        : support.GetProperty("ToKey").GetString() == key
                )
            );
        }

        static (string Name, string Prefix, string Path) Decode(string raw)
        {
            Assert.True(PacketCodec.TryDecode(Convert.FromHexString(raw), out var frame));
            var advert = AdvertCodec
                .Decode(frame.Payload.AsSpan())
                .Match(
                    left: error => throw new InvalidOperationException(error.ToString()),
                    right: value => value
                );
            Assert.True(AdvertAppDataCodec.TryDecode(advert.AppData.AsSpan(), out var data));
            return (
                data!.Name!,
                Convert.ToHexStringLower(advert.PublicKey.AsSpan(..3)),
                Convert.ToHexStringLower(frame.Path.AsSpan())
            );
        }
    }
}
