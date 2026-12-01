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
using Pulsas.Persistence;
using Pulsas.Persistence.Nodes;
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
        return await AdvertCodec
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
                        Either<ProcessAdvertError, Unit>.Left(ProcessAdvertError.InvalidSignature)
                    ),
                right: metadata =>
                    PersistAsync(
                        input.Advert.PublicKey.ToArray(),
                        input.Advert.Timestamp,
                        metadata,
                        cancellationToken
                    )
            );
    }

    public async Task<Either<ProcessAdvertError, Unit>> ProcessStoredAdvertAsync(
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
            .Select(row => new { row.ArrivedAt, row.Packet!.Content.PayloadFacts })
            .SingleOrDefaultAsync(cancellationToken);
        if (stored?.PayloadFacts is not { PublicKey: { } key, Advert: { } advert })
        {
            return Either<ProcessAdvertError, Unit>.Left(ProcessAdvertError.MissingVerifiedAdvert);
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
        return await PersistAsync(
            Convert.FromHexString(key),
            advert.Timestamp,
            ReadAcceptedMetadata(claims, advert.Timestamp, stored.ArrivedAt.ToDateTimeOffset()),
            cancellationToken
        );
    }

    private async Task<Either<ProcessAdvertError, Unit>> PersistAsync(
        byte[] key,
        uint timestamp,
        Option<Metadata> metadata,
        CancellationToken cancellationToken
    )
    {
        var now = clock.GetCurrentInstant();
        if (await database.MeshNodes.AnyAsync(node => node.PublicKey == key, cancellationToken))
        {
            await UpdateMetadataAsync(key, metadata, timestamp, now, cancellationToken);
            return Unit.Value;
        }

        return await CreateNodeAsync(key, metadata, timestamp, now, cancellationToken);
    }

    private async Task<Either<ProcessAdvertError, Unit>> CreateNodeAsync(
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
            }
        );
        database.MeshNodes.Add(node);
        try
        {
            await database.SaveChangesAsync(cancellationToken);
            return Unit.Value;
        }
        catch (DbUpdateException exception)
            when (PostgresWriteErrors.PublicUniqueViolation(exception)
                    is ("node_information", "IX_node_information_PublicKey")
            )
        {
            return Either<ProcessAdvertError, Unit>.Left(ProcessAdvertError.ConcurrentNodeCreation);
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

    private Task UpdateMetadataAsync(
        byte[] key,
        Option<Metadata> metadata,
        long timestamp,
        Instant now,
        CancellationToken cancellationToken
    ) =>
        metadata.Match(
            none: () => Task.CompletedTask,
            some: value => UpdateMetadataAsync(key, value, timestamp, now, cancellationToken)
        );

    private Task UpdateMetadataAsync(
        byte[] key,
        Metadata metadata,
        long timestamp,
        Instant now,
        CancellationToken cancellationToken
    ) =>
        database
            .MeshNodes.Where(node =>
                node.PublicKey == key
                && (
                    node.AdvertMetadataTimestamp == null || node.AdvertMetadataTimestamp < timestamp
                )
            )
            .ExecuteUpdateAsync(
                setters =>
                    setters
                        .SetProperty(node => node.Name, node => metadata.Name ?? node.Name)
                        .SetProperty(node => node.Role, metadata.Role)
                        .SetProperty(
                            node => node.Location,
                            node => metadata.UpdatesLocation ? metadata.Location : node.Location
                        )
                        .SetProperty(node => node.ModifiedAt, now)
                        .SetProperty(node => node.AdvertMetadataTimestamp, timestamp),
                cancellationToken
            );

    private record Metadata(string? Name, NodeRole Role, bool UpdatesLocation, Point? Location);
}
