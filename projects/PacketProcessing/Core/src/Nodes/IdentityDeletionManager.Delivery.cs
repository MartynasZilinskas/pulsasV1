using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pulsas.MeshCore.Packets;
using Pulsas.Persistence;

namespace Pulsas.PacketProcessing.Core.Nodes;

public partial class IdentityDeletionManager
{
    private static async Task InspectDeliveryAsync(
        TrackingDbContext db,
        Plan plan,
        CancellationToken cancellationToken
    )
    {
        await using var copies = await DeliveryCopies.AttachAsync(db, cancellationToken);
        var known = plan.Receptions.ToHashSet();
        var references = new List<(string Table, long Id, Guid Reception)>();
        foreach (var table in DeliveryCopies.Relations)
        {
            var rows = copies
                .Set<DeliveryCopies.Copy>(table)
                .AsNoTracking()
                .OrderBy(r => r.MessageId);
            await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(cancellationToken))
            {
                try
                {
                    var envelope = Unwrap(row.Envelope);
                    if (table.EndsWith("quarantine", StringComparison.Ordinal))
                    {
                        envelope = Unwrap(envelope.GetProperty("OriginalEnvelope").GetString());
                    }
                    var reception = envelope.GetProperty("ReceptionId").GetGuid();
                    if (!envelope.TryGetProperty("Topic", out var topic))
                    {
                        if (table is "q_ingestion" or "a_ingestion")
                        {
                            throw new JsonException();
                        }
                        if (
                            row.Headers != null
                            && Unwrap(row.Headers).TryGetProperty("x-pgmq-group", out var group)
                            && group.GetString() is { } identity
                            && plan.Groups.Contains(identity)
                        )
                        {
                            known.Add(reception);
                        }
                        references.Add((table, row.MessageId, reception));
                        continue;
                    }
                    var data = envelope.GetProperty("OriginalReport");
                    var original =
                        data.ValueKind == JsonValueKind.Array
                            ? data.EnumerateArray().Select(v => v.GetByte()).ToArray()
                            : data.GetBytesFromBase64();
                    var parts = topic.GetString()?.Split('/');
                    var target =
                        parts is ["meshcore", _, var observer, "packets" or "status"]
                        && plan.Matches(observer);
                    if (!target && !known.Contains(reception))
                    {
                        var report = JsonSerializer.Deserialize<JsonElement>(original);
                        if (!Mentions(report, plan.Key) && !Mentions(envelope, plan.Key))
                        {
                            continue;
                        }
                        if (
                            parts is not ["meshcore", _, _, "packets"]
                            || !report.TryGetProperty("raw", out var raw)
                            || !IdentifyingPacket(raw, plan.Key)
                        )
                        {
                            plan.Blocker =
                                "Full key mentioned in unrelated delivery evidence. Resolve before removal.";
                            continue;
                        }
                    }
                    known.Add(reception);
                    plan.Queue.Add((table, row.MessageId));
                    plan.Pending |= table == "q_ingestion";
                }
                catch (Exception error)
                    when (error
                            is JsonException
                                or InvalidOperationException
                                or KeyNotFoundException
                                or FormatException
                    )
                {
                    plan.Blocker =
                        "Unrecognized delivery evidence; inspect the queue or archive before removal.";
                }
            }
        }
        foreach (var item in references.Where(item => known.Contains(item.Reception)))
        {
            plan.Queue.Add((item.Table, item.Id));
            plan.Pending |= item.Table == "q_packet_content";
        }
    }

    private static bool IdentifyingPacket(JsonElement raw, string key)
    {
        if (raw.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        var bytes = Convert.FromHexString(
            raw.GetString()!.Replace(" ", "", StringComparison.Ordinal)
        );
        return PacketCodec
            .Decode(bytes)
            .Match(
                left: _ => false,
                right: p => Identifies(p.PacketType, p.Payload.AsSpan(), Convert.FromHexString(key))
            );
    }

    private static bool Mentions(JsonElement value, string key) =>
        value.ValueKind switch
        {
            JsonValueKind.Object => value
                .EnumerateObject()
                .Any(p =>
                    p.Name.Contains(key, StringComparison.OrdinalIgnoreCase)
                    || Mentions(p.Value, key)
                ),
            JsonValueKind.Array => value.EnumerateArray().Any(v => Mentions(v, key)),
            JsonValueKind.String => value
                .GetString()!
                .Replace(" ", "", StringComparison.Ordinal)
                .Contains(key, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };

    private static JsonElement Unwrap(string? json)
    {
        var value = JsonSerializer.Deserialize<JsonElement>(json ?? throw new JsonException());
        return value.ValueKind == JsonValueKind.String
            ? JsonSerializer.Deserialize<JsonElement>(value.GetString()!)
            : value;
    }

    private static async Task RemoveCopiesAsync(
        TrackingDbContext db,
        Plan plan,
        CancellationToken cancellationToken
    )
    {
        await using var copies = await DeliveryCopies.AttachAsync(db, cancellationToken);
        foreach (var table in plan.Queue.GroupBy(q => q.Table))
        {
            var ids = table.Select(q => q.Id).ToArray();
            if (
                await copies
                    .Set<DeliveryCopies.Copy>(table.Key)
                    .Where(q => ids.Contains(q.MessageId))
                    .ExecuteDeleteAsync(cancellationToken) != ids.Length
            )
            {
                throw new InvalidOperationException("Delivery evidence changed during removal.");
            }
        }
    }
}
