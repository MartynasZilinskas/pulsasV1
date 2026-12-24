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
        return result.Select(_ => Unit.Value);
    }

    public async Task<Either<ProcessAdvertError, Option<Guid>>> ProcessStoredAdvertAsync(
        Guid receptionId,
        CancellationToken cancellationToken
    )
    {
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
                ReporterKey = row.Association == PacketAssociation.Unverified
                    ? null
                    : row.Observer.PublicKey,
                row.Packet!.ContentId,
                row.Packet!.Content.PayloadFacts,
                Packet = new AdvertPacket(row.Packet.Id, row.Packet.PathPrefixWidth),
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
            .Select(value => value with { Packet = stored.Packet });
        var target = Convert.FromHexString(key);
        if (
            advert is not { RoleCode: (int)NodeRole.Sensor, Sensor: { } reading }
            || metadata == Option<Metadata>.None
        )
        {
            return await PersistAsync(target, advert.Timestamp, metadata, cancellationToken);
        }

        await using var transaction = database.Database.CurrentTransaction is null
            ? await database.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var result = await PersistAsync(target, advert.Timestamp, metadata, cancellationToken);
        if (result.Match(left: _ => true, right: _ => false))
        {
            return result;
        }
        // Watermark and visible change govern node metadata, not historical samples.
        if (
            !await database.DeviceMeasurements.AnyAsync(
                row => row.ContentId == stored.ContentId,
                cancellationToken
            )
        )
        {
            var nodeId = await database
                .MeshNodes.Where(n => n.PublicKey == target)
                .Select(n => n.Id)
                .SingleAsync(cancellationToken);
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
        var now = clock.GetCurrentInstant();
        var existing = await database
            .MeshNodes.Where(node => node.PublicKey == key)
            .Select(node => new
            {
                node.Id,
                HasAcceptedAdvert = node.AdvertMetadataTimestamp != null,
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (existing is not null)
        {
            return await metadata.Match(
                none: () => Task.FromResult(Option<Guid>.None),
                some: value =>
                    UpdateMetadataAsync(
                        existing.Id,
                        existing.HasAcceptedAdvert,
                        value,
                        timestamp,
                        now,
                        cancellationToken
                    )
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
                node.LatestAdvertPacketId = value.Packet?.Id;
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
        bool hadAcceptedAdvert,
        Metadata metadata,
        long timestamp,
        Instant now,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = database.Database.CurrentTransaction is null
            ? await database.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var identity = database.MeshNodes.Where(node => node.Id == id);
        // Even identical metadata advances the watermark. The update holds the row lock
        // until commit, so visible-change detection cannot race another advert.
        var accepted = await identity
            .Where(node =>
                node.AdvertMetadataTimestamp == null || node.AdvertMetadataTimestamp < timestamp
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(node => node.ModifiedAt, now)
                        .SetProperty(node => node.AdvertMetadataTimestamp, timestamp),
                cancellationToken
            );
        var changed = Option<Guid>.None;
        if (accepted != 0)
        {
            var location = metadata.Location;
            var packetId = metadata.Packet?.Id;
            var width = metadata.Packet?.Width;
            // A new packet with the same width changes provenance, not the registry display.
            var visibleChange =
                !hadAcceptedAdvert
                || await identity
                    .Select(node =>
                        (metadata.Name != null && node.Name != metadata.Name)
                        || node.Role != metadata.Role
                        || (metadata.UpdatesLocation && node.Location != location)
                        || (
                            node.LatestAdvertPacket == null
                                ? (short?)null
                                : node.LatestAdvertPacket.PathPrefixWidth
                        ) != width
                    )
                    .SingleAsync(cancellationToken);
            await identity.ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(
                            node => node.SourceType,
                            node =>
                                node.SourceType == MeshNodeSourceType.MqttBroker
                                    ? MeshNodeSourceType.ObservedAdvert
                                    : node.SourceType
                        )
                        .SetProperty(node => node.LatestAdvertPacketId, packetId)
                        .SetProperty(node => node.Name, node => metadata.Name ?? node.Name)
                        .SetProperty(node => node.Role, metadata.Role)
                        .SetProperty(
                            node => node.Location,
                            node => metadata.UpdatesLocation ? metadata.Location : node.Location
                        ),
                cancellationToken
            );

            if (visibleChange)
            {
                changed = Option.Some(id);
            }
        }
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return changed;
    }

    private record AdvertPacket(Guid Id, short Width);

    private record Metadata(string? Name, NodeRole Role, bool UpdatesLocation, Point? Location)
    {
        public AdvertPacket? Packet { get; init; }
    }
}
