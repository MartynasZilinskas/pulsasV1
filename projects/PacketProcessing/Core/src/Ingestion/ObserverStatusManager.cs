using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Ingestion;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Observers;
using static Pulsas.PacketProcessing.Contracts.Ingestion.IObserverStatusManager;

namespace Pulsas.PacketProcessing.Core.Ingestion;

public class ObserverStatusManager(TrackingDbContext database, IClock clock)
    : IObserverStatusManager
{
    public async Task<Either<StatusError, StatusResult>> RecordStatusAsync(
        StatusInput input,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Decode(input) is not { } report)
        {
            return Either<StatusError, StatusResult>.Left(StatusError.InvalidStatus);
        }
        var region = input.Context.Region;
        if (!await database.Regions.AnyAsync(row => row.Code == region, cancellationToken))
        {
            return Either<StatusError, StatusResult>.Left(StatusError.UnknownRegion);
        }
        var key = Convert.FromHexString(input.Context.ExpectedObserver);
        var observer = await database.Observers.SingleOrDefaultAsync(
            row => row.PublicKey == key,
            cancellationToken
        );
        var created = observer is null;
        if (observer is null)
        {
            var now = clock.GetCurrentInstant();
            observer = new StoredObserver
            {
                Id = GuidV7.Create(clock),
                PublicKey = key,
                CreatedAt = now,
                ModifiedAt = now,
            };
            await ObserverNodes.AddObserverAsync(database, observer, clock, cancellationToken);
        }
        // First accepted report wins ties, including redeliveries from other workers.
        if (report.At <= observer.LastStatusAt)
        {
            return new StatusResult(new StatusResult.Ignored());
        }
        if (report.Online)
        {
            if (
                observer.OnlineSince is null
                || observer.LastStatusAt <= report.At - ObserverRow.Freshness
            )
            {
                observer.OnlineSince = report.At;
            }
            observer.LastOnlineAt = report.At;
        }
        else
        {
            observer.OnlineSince = null;
        }
        observer.LastStatusAt = report.At;
        observer.StatusRegionCode = region;
        observer.Name = report.Name ?? observer.Name;
        observer.FirmwareVersion = report.FirmwareVersion ?? observer.FirmwareVersion;
        observer.HardwareModel = report.HardwareModel ?? observer.HardwareModel;
        observer.ClientVersion = report.ClientVersion ?? observer.ClientVersion;
        // A missing or malformed uptime keeps the last reported device sample.
        observer.DeviceUptimeSeconds = report.DeviceUptimeSeconds ?? observer.DeviceUptimeSeconds;
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return new StatusResult(new StatusResult.Changed(observer.Id, created));
        }
        catch (DbUpdateException exception)
            when (exception is DbUpdateConcurrencyException
                || PostgresWriteErrors.NodeKeyConflict(exception)
                || PostgresWriteErrors.PublicUniqueViolation(exception)
                    is ("observers", "ux_observers_key")
            )
        {
            return Either<StatusError, StatusResult>.Left(StatusError.ConcurrentWrite);
        }
    }

    private record Report(
        Instant At,
        bool Online,
        string? Name,
        string? FirmwareVersion,
        string? HardwareModel,
        string? ClientVersion,
        long? DeviceUptimeSeconds
    );

    private static Report? Decode(StatusInput input)
    {
        var context = input.Context;
        if (
            context.Source != "mqtt"
            || context.ExpectedObserver is not { Length: 64 }
            || !context.ExpectedObserver.All(char.IsAsciiHexDigit)
            || input.Payload.IsDefaultOrEmpty
            || input.Payload.Length > 4096
        )
        {
            return null;
        }
        try
        {
            using var document = JsonDocument.Parse(input.Payload.AsMemory());
            var root = document.RootElement;
            if (
                root.ValueKind != JsonValueKind.Object
                || !string.Equals(
                    Text("origin_id"),
                    context.ExpectedObserver,
                    StringComparison.OrdinalIgnoreCase
                )
                || Text("status") is not { } state
                || state is not ("online" or "offline")
                || Text("timestamp") is not { } time
                || !(
                    time.EndsWith('Z')
                    || time.Length >= 6 && time[^6] is '+' or '-' && time[^3] == ':'
                )
                || !root.GetProperty("timestamp").TryGetDateTimeOffset(out var timestamp)
                || timestamp - context.ArrivedAt > TimeSpan.FromSeconds(5)
            )
            {
                return null;
            }
            var name = Text("origin")?.Trim();
            if (name is { Length: > 128 } || name?.Any(char.IsControl) == true)
            {
                return null;
            }
            // Compare at the same precision as PostgreSQL, including on the first write.
            var at = Instant.FromDateTimeOffset(
                timestamp.AddTicks(-(timestamp.Ticks % TimeSpan.TicksPerMicrosecond))
            );
            return new(
                at,
                state == "online",
                string.IsNullOrEmpty(name) ? null : name,
                DeviceText("firmware_version"),
                DeviceText("model"),
                DeviceText("client_version"),
                UptimeSeconds()
            );

            // CoreScope reports device uptime under stats; accept a top-level fallback.
            // Invalid samples stay absent so the last valid value survives the heartbeat.
            long? UptimeSeconds() =>
                Seconds(root.TryGetProperty("stats", out var stats) ? stats : null)
                ?? Seconds(root);

            static long? Seconds(JsonElement? parent)
            {
                if (parent is null || parent.Value.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }
                var container = parent.Value;
                if (
                    !container.TryGetProperty("uptime_secs", out var value)
                    || value.ValueKind != JsonValueKind.Number
                )
                {
                    return null;
                }
                if (value.TryGetInt64(out var seconds))
                {
                    return seconds >= 0 ? seconds : null;
                }
                // Tolerate integral JSON floats, but stay strictly inside Int64.
                const double exclusiveUpperBound = 9_223_372_036_854_775_808d;
                return
                    value.TryGetDouble(out var number)
                    && number >= 0
                    && number < exclusiveUpperBound
                    && number == Math.Floor(number)
                    ? (long)number
                    : null;
            }

            // Optional device metadata must not invalidate an otherwise valid heartbeat.
            string? DeviceText(string property)
            {
                var value = Text(property)?.Trim();
                return value is { Length: > 0 } && !value.Any(char.IsControl) ? value : null;
            }

            string? Text(string property) =>
                root.TryGetProperty(property, out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
