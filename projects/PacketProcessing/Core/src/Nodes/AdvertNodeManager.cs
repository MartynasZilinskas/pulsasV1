using Funcky;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using NodaTime;
using Pulsas.Core.Geography;
using Pulsas.MeshCore.Nodes;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.PacketProcessing.Contracts.Telemetry;
using Pulsas.Persistence;
using Pulsas.Persistence.Nodes;
using Pulsas.Persistence.Receptions;
using Pulsas.Persistence.Telemetry;
using static Pulsas.PacketProcessing.Contracts.Nodes.IAdvertNodeManager;
using AdvertSignatureStatus = Pulsas.Persistence.Packets.AdvertSignatureStatus;

namespace Pulsas.PacketProcessing.Core.Nodes;

// A node projection only: packet/reception evidence is deliberately not fabricated.
public class AdvertNodeManager(TrackingDbContext database, IClock clock) : IAdvertNodeManager
{
    private const int MaximumFutureSkewSeconds = 300;

    public async Task<Either<ProcessAdvertError, Unit>> ProcessAdvertAsync(
        ProcessAdvertInput input,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var tx =
            database.Database.CurrentTransaction == null
                ? await database.Database.BeginTransactionAsync(cancellationToken)
                : null;
        await IdentityGate.AcquireAsync(database, false, cancellationToken);
        // Interpretation records are constructible by callers; verify the signed bytes here.
        var result = await AdvertCodec
            .ValidateSignature(input.Advert)
            .Select(_ =>
                ReadAcceptedMetadata(
                    AdvertAppDataCodec
                        .Decode(input.Advert.AppData.AsSpan())
                        .RightOrNone()
                        .Flatten(),
                    input.Advert.Timestamp,
                    input.ArrivedAt
                )
            )
            .Match(
                left: _ =>
                    Task.FromResult(
                        Either<ProcessAdvertError, Option<Guid>>.Left(
                            ProcessAdvertError.InvalidSignature
                        )
                    ),
                right: metadata =>
                    PersistAsync(
                        input.Advert.PublicKey.ToArray(),
                        input.Advert.Timestamp,
                        metadata,
                        cancellationToken
                    )
            );
        if (tx != null && result.Match(left: _ => false, right: _ => true))
        {
            await tx.CommitAsync(cancellationToken);
        }
        return result.Select(_ => Unit.Value);
    }

    public async Task<Either<ProcessAdvertError, Option<Guid>>> ProcessStoredAdvertAsync(
        Guid receptionId,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = database.Database.CurrentTransaction is null
            ? await database.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await IdentityGate.AcquireAsync(database, false, cancellationToken);
        var stored = await database
            .MeshPacketReceptions.Where(row =>
                row.Id == receptionId
                && row.Packet != null
                && row.Packet.Content.Type == PacketType.Advert
                && row.Packet.Content.PayloadVersion == MeshCorePacket.SupportedPayloadVersion
                && row.Packet.Content.SignatureVerification.Status == AdvertSignatureStatus.Verified
            )
            .Select(row => new
            {
                row.ArrivedAt,
                ObserverKey = row.Observer.PublicKey,
                ReporterKey = row.Association == PacketAssociation.Unverified
                    ? null
                    : row.Observer.PublicKey,
                row.Packet!.ContentId,
                row.Packet.Content.PayloadHash,
                row.Packet!.Content.PayloadFacts,
                row.Packet.Id,
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (stored?.PayloadFacts is not { PublicKey: { } key, Advert: { } advert })
        {
            return Either<ProcessAdvertError, Option<Guid>>.Left(
                ProcessAdvertError.MissingVerifiedAdvert
            );
        }

        var claims = advert.RoleCode is { } role
            ? Option.Some(
                new AdvertAppData(
                    (NodeRole)role,
                    advert.LatitudeMicrodegrees,
                    advert.LongitudeMicrodegrees,
                    Name: advert.Name
                )
            )
            : Option<AdvertAppData>.None;
        var metadata = ReadAcceptedMetadata(
                claims,
                advert.Timestamp,
                stored.ArrivedAt.ToDateTimeOffset()
            )
            .Select(value => value with { PacketId = stored.Id });
        var target = Convert.FromHexString(key);
        if (
            await database.IdentityPolicies.AnyAsync(
                p => p.Blocked && (p.PublicKey == target || p.PublicKey == stored.ObserverKey),
                cancellationToken
            )
        )
        {
            return Option<Guid>.None;
        }
        if (
            advert is not { RoleCode: (int)NodeRole.Sensor, Sensor: { } reading }
            || metadata == Option<Metadata>.None
        )
        {
            var change = await PersistAsync(target, advert.Timestamp, metadata, cancellationToken);
            if (transaction != null && change.Match(left: _ => false, right: _ => true))
            {
                await transaction.CommitAsync(cancellationToken);
            }
            return change;
        }
        var result = await PersistAsync(target, advert.Timestamp, metadata, cancellationToken);
        if (result.Match(left: _ => true, right: _ => false))
        {
            return result;
        }
        // Watermark and visible change govern node metadata, not historical samples.
        var nodeId = await database
            .MeshNodes.Where(n => n.PublicKey == target)
            .Select(n => n.Id)
            .SingleAsync(cancellationToken);
        await IdentityGate.CoordinateTelemetryAsync(database, nodeId, false, cancellationToken);
        if (
            !await database.DeviceMeasurements.AnyAsync(
                row => row.ContentId == stored.ContentId,
                cancellationToken
            )
            && !await database.RemovedSensorAdverts.AnyAsync(
                marker => marker.NodeId == nodeId && marker.PayloadHash == stored.PayloadHash,
                cancellationToken
            )
        )
        {
            var reporter = await database
                .MeshNodes.Where(n => n.PublicKey == stored.ReporterKey)
                .Select(n => (Guid?)n.Id)
                .SingleOrDefaultAsync(cancellationToken);
            if (reading.BatteryMillivolts is > 0 and <= 10000)
            {
                Add(DeviceMetric.BatteryVoltage, reading.BatteryMillivolts / 1000m);
            }
            if (reading.TemperatureHundredths is >= -5000 and <= 10000)
            {
                Add(DeviceMetric.Temperature, reading.TemperatureHundredths / 100m);
            }
            try
            {
                await database.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException error) when (PostgresWriteErrors.MeasurementConflict(error))
            {
                return Either<ProcessAdvertError, Option<Guid>>.Left(
                    ProcessAdvertError.ConcurrentMeasurement
                );
            }

            void Add(DeviceMetric metric, decimal value) =>
                database.DeviceMeasurements.Add(
                    new DeviceMeasurement
                    {
                        Id = GuidV7.Create(clock),
                        NodeId = nodeId,
                        ReporterNodeId = reporter,
                        ContentId = stored.ContentId,
                        Source = MeasurementSource.SignedSensorAdvert,
                        Metric = metric,
                        Value = value,
                        SampledAt = Instant.FromUnixTimeSeconds(advert.Timestamp),
                        ArrivedAt = stored.ArrivedAt,
                    }
                );
        }
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return result;
    }

    private async Task<Either<ProcessAdvertError, Option<Guid>>> PersistAsync(
        byte[] key,
        uint timestamp,
        Option<Metadata> metadata,
        CancellationToken cancellationToken
    )
    {
        if (
            await database.IdentityPolicies.AnyAsync(
                p => p.Blocked && p.PublicKey == key,
                cancellationToken
            )
        )
        {
            return Option<Guid>.None;
        }
        var now = clock.GetCurrentInstant();
        var existing = await database
            .MeshNodes.Where(node => node.PublicKey == key)
            .Select(node => (Guid?)node.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            return await metadata.Match(
                none: () => Task.FromResult(Option<Guid>.None),
                some: value =>
                    UpdateMetadataAsync(existing.Value, value, timestamp, now, cancellationToken)
            );
        }

        return await CreateNodeAsync(key, metadata, timestamp, now, cancellationToken);
    }

    private async Task<Either<ProcessAdvertError, Option<Guid>>> CreateNodeAsync(
        byte[] key,
        Option<Metadata> metadata,
        long timestamp,
        Instant now,
        CancellationToken cancellationToken
    )
    {
        var node = new MeshNode
        {
            Id = GuidV7.Create(clock),
            PublicKey = key,
            CreatedAt = now,
            SourceType = MeshNodeSourceType.ObservedAdvert,
        };
        metadata.Switch(
            none: () => { },
            some: value =>
            {
                node.Name = value.Name;
                node.Role = value.Role;
                node.Location = value.Location;
                node.ModifiedAt = now;
                node.AdvertMetadataTimestamp = timestamp;
                node.LatestAdvertPacketId = value.PacketId;
            }
        );
        database.MeshNodes.Add(node);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return Option.Some(node.Id);
        }
        catch (DbUpdateException exception) when (PostgresWriteErrors.NodeKeyConflict(exception))
        {
            return Either<ProcessAdvertError, Option<Guid>>.Left(
                ProcessAdvertError.ConcurrentNodeCreation
            );
        }
    }

    private static Option<Metadata> ReadAcceptedMetadata(
        Option<AdvertAppData> claims,
        uint timestamp,
        DateTimeOffset arrivedAt
    ) =>
        claims
            .Where(_ => timestamp <= arrivedAt.ToUnixTimeSeconds() + MaximumFutureSkewSeconds)
            .Where(HasStorableName)
            .SelectMany(ResolveMetadataLocation);

    // PostgreSQL text cannot contain NUL; do not partially apply this advert.
    private static bool HasStorableName(AdvertAppData claims) =>
        claims.Name?.Contains('\0') != true;

    private static Option<Metadata> ResolveMetadataLocation(AdvertAppData claims) =>
        Option
            .FromNullable(claims.LatitudeMicrodegrees)
            .Match(
                none: () => Option.Some(new Metadata(claims.Name, claims.Role, false, null)),
                // The codec guarantees that coordinates are both present or both absent.
                some: latitude =>
                    GeoLocation
                        .FromMicrodegrees(latitude, claims.LongitudeMicrodegrees!.Value)
                        .Select(location => new Metadata(
                            claims.Name,
                            claims.Role,
                            true,
                            AdvertLocation(location)
                        ))
            );

    private static Point? AdvertLocation(GeoLocation location) =>
        location switch
        {
            // Explicit zero-pair reset is ADVERT policy, not geographic validity.
            { LatitudeMicrodegrees: 0, LongitudeMicrodegrees: 0 } => null,
            _ => new Point(
                location.LongitudeMicrodegrees / 1e6,
                location.LatitudeMicrodegrees / 1e6
            )
            {
                SRID = 4326,
            },
        };

    private async Task<Option<Guid>> UpdateMetadataAsync(
        Guid id,
        Metadata metadata,
        long timestamp,
        Instant now,
        CancellationToken cancellationToken
    )
    {
        // Advancing the signed watermark changes the schedule even for an identical advert.
        var accepted = await database
            .MeshNodes.Where(node => node.Id == id)
            .Where(node =>
                node.AdvertMetadataTimestamp == null || node.AdvertMetadataTimestamp < timestamp
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(node => node.ModifiedAt, now)
                        .SetProperty(node => node.AdvertMetadataTimestamp, timestamp)
                        .SetProperty(
                            node => node.SourceType,
                            node =>
                                node.SourceType == MeshNodeSourceType.MqttBroker
                                    ? MeshNodeSourceType.ObservedAdvert
                                    : node.SourceType
                        )
                        .SetProperty(node => node.LatestAdvertPacketId, metadata.PacketId)
                        .SetProperty(node => node.Name, node => metadata.Name ?? node.Name)
                        .SetProperty(node => node.Role, metadata.Role)
                        .SetProperty(
                            node => node.Location,
                            node => metadata.UpdatesLocation ? metadata.Location : node.Location
                        ),
                cancellationToken
            );

        return accepted == 0 ? default : Option.Some(id);
    }

    private record Metadata(string? Name, NodeRole Role, bool UpdatesLocation, Point? Location)
    {
        public Guid? PacketId { get; init; }
    }
}
