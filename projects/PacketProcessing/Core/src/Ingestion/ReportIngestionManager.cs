using System.Security.Cryptography;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Ingestion;
using Pulsas.PacketProcessing.Contracts.Processing;
using Pulsas.PacketProcessing.Core.Processing;
using Pulsas.Persistence;
using Pulsas.Persistence.Brokers;
using Pulsas.Persistence.Chat;
using Pulsas.Persistence.Observers;
using Pulsas.Persistence.Packets;
using Pulsas.Persistence.Receptions;
using Pulsas.Persistence.Scopes;
using static Pulsas.PacketProcessing.Contracts.Ingestion.IReportIngestionManager;

namespace Pulsas.PacketProcessing.Core.Ingestion;

public class ReportIngestionManager(
    TrackingDbContext database,
    IClock clock,
    ITransportScopeMatcher? scopes = null
) : IReportIngestionManager
{
    public async Task<Either<IngestReportError, IngestReportResult>> IngestReportAsync(
        IngestReportInput input,
        CancellationToken cancellationToken
    )
    {
        await using var tx =
            database.Database.CurrentTransaction == null
                ? await database.Database.BeginTransactionAsync(cancellationToken)
                : null;
        await IdentityGate.AcquireAsync(database, false, cancellationToken);
        var result = await PacketProcessingManager
            .ProcessReport(input.Report)
            .Match(
                left: error =>
                    Task.FromResult(
                        Either<IngestReportError, IngestReportResult>.Left(
                            new IngestReportError.InvalidReport(error)
                        )
                    ),
                right: interpreted => StoreReportAsync(input, interpreted, cancellationToken)
            );
        if (tx != null && result.Match(left: _ => false, right: _ => true))
        {
            await tx.CommitAsync(cancellationToken);
        }
        return result;
    }

    private async Task<Either<IngestReportError, IngestReportResult>> StoreReportAsync(
        IngestReportInput input,
        IPacketProcessingManager.Result interpreted,
        CancellationToken cancellationToken
    )
    {
        var outcome = interpreted.Packet;
        var observerKey = Convert.FromHexString(interpreted.Report.Observer);
        if (
            await database.IdentityPolicies.AnyAsync(
                p => p.Blocked && p.PublicKey == observerKey,
                cancellationToken
            )
            || (
                outcome is PacketOutcome.Decoded candidate
                && candidate.Packet.PacketType == PacketType.Advert
                && await BlockedReports.SignedAsync(
                    database,
                    candidate.Packet.PacketType,
                    candidate.Packet.PayloadVersion,
                    candidate.Packet.Payload.ToArray(),
                    cancellationToken
                )
            )
        )
        {
            return new IngestReportResult(new IngestReportResult.Suppressed());
        }
        byte[]? raw = outcome switch
        {
            PacketOutcome.Decoded decoded => [.. decoded.Raw],
            PacketOutcome.Malformed malformed => [.. malformed.Raw],
            PacketOutcome.Absent or PacketOutcome.InvalidHex => null,
            null => throw new InvalidOperationException("Uninitialized packet outcome."),
        };
        var identity = raw is null ? null : ReceptionIdentity.Create(interpreted.Report, raw);
        if (identity is not null)
        {
            var existing = await database.MeshPacketReceptions.SingleOrDefaultAsync(
                item => item.ReceptionIdentity == identity,
                cancellationToken
            );
            if (existing is not null)
            {
                return new IngestReportResult(new IngestReportResult.Duplicate(existing.Id));
            }
        }
        var region = await database.Regions.SingleOrDefaultAsync(
            item => item.Code == interpreted.Input.Context.Region,
            cancellationToken
        );
        if (region is null)
        {
            return Either<IngestReportError, IngestReportResult>.Left(
                new IngestReportError.UnknownRegion()
            );
        }

        var now = clock.GetCurrentInstant();
        var observer = await database.Observers.SingleOrDefaultAsync(
            item => item.PublicKey == observerKey,
            cancellationToken
        );
        var newObserver = observer is null;
        observer ??= new StoredObserver
        {
            Id = GuidV7.Create(clock),
            PublicKey = observerKey,
            CreatedAt = now,
            ModifiedAt = now,
        };

        var broker = await database.Brokers.SingleOrDefaultAsync(
            item => item.Endpoint == input.BrokerEndpoint,
            cancellationToken
        );
        var newBroker = broker is null;
        broker ??= new StoredBroker
        {
            Id = GuidV7.Create(clock),
            Endpoint = input.BrokerEndpoint,
            Name = input.BrokerEndpoint,
            CreatedAt = now,
            ModifiedAt = now,
        };

        MeshPacket? packet = null;
        var publicMessage = Option<LinkedPublicMessage>.None;
        var decodeError = outcome switch
        {
            PacketOutcome.Absent => "absent",
            PacketOutcome.InvalidHex => "invalid_hex",
            PacketOutcome.Malformed malformed => $"malformed:{malformed.Error}",
            PacketOutcome.Decoded => null,
            null => throw new InvalidOperationException("Uninitialized packet outcome."),
        };

        if (outcome is PacketOutcome.Decoded decodedPacket)
        {
            var corePacket = decodedPacket.Packet;
            var payload = corePacket.Payload.ToArray();
            var payloadHash = SHA256.HashData(payload);
            var content = await database.PacketContents.SingleOrDefaultAsync(
                item =>
                    item.Type == corePacket.PacketType
                    && item.PayloadVersion == corePacket.PayloadVersion
                    && item.PayloadHash == payloadHash,
                cancellationToken
            );
            if (content is null)
            {
                content = new StoredPacketContent
                {
                    Id = GuidV7.Create(clock),
                    DisplayAlias = await PacketAliasDelivery.NewGroupAliasAsync(
                        database,
                        (byte)corePacket.PacketType,
                        (byte)corePacket.PayloadVersion,
                        payloadHash,
                        cancellationToken
                    ),
                    Type = corePacket.PacketType,
                    PayloadVersion = (short)corePacket.PayloadVersion,
                    PayloadHash = payloadHash,
                    Payload = payload,
                };
                database.PacketContents.Add(content);
            }
            else if (!content.Payload.AsSpan().SequenceEqual(payload))
            {
                throw new InvalidOperationException("Content digest collision.");
            }
            else if (corePacket.PacketType == PacketType.GroupText && corePacket.IsSupportedVersion)
            {
                if (content.ChatMessageId is null)
                {
                    await ChatContentLock.AcquireAsync(database, content.Id, cancellationToken);
                }

                // This scalar projection bypasses the tracked content's pre-lock snapshot.
                publicMessage = Option.FromNullable(
                    await database
                        .PacketContents.Where(row =>
                            row.Id == content.Id
                            && row.ChatMessage != null
                            && row.ChatMessage.Channel.Public
                            && row.ChatMessage.Channel.Active
                        )
                        .Select(row => new LinkedPublicMessage(
                            row.ChatMessage!.ChannelId,
                            row.ChatMessage.Id
                        ))
                        .SingleOrDefaultAsync(cancellationToken)
                );
            }

            var packetHash = SHA256.HashData(raw!);
            packet = await database.MeshPackets.SingleOrDefaultAsync(
                item => item.PacketHash == packetHash,
                cancellationToken
            );
            if (packet is null)
            {
                packet = new MeshPacket
                {
                    Id = GuidV7.Create(clock),
                    ContentId = content.Id,
                    Content = content,
                    PacketHash = packetHash,
                    ShortHash = Convert
                        .ToBase64String(packetHash)
                        .TrimEnd('=')
                        .Replace('+', '-')
                        .Replace('/', '_'),
                    PayloadHash = payloadHash,
                    Type = corePacket.PacketType,
                    RouteType = corePacket.RouteType,
                    TransportCodes = corePacket.HasTransportCodes
                        ? corePacket.TransportCodes.ToArray()
                        : null,
                    PathPrefixWidth = (short)corePacket.PathWidth,
                    PathPrefixes = CapturePathPrefixes(corePacket),
                    TraceProgressLength = corePacket
                        is {
                            PacketType: PacketType.Trace,
                            IsSupportedVersion: true,
                            IsSupportedPathWidth: true
                        }
                        ? (short)corePacket.PathCount
                        : null,
                    RawPacket = raw!,
                    LastPathStepId = null,
                };
                if (scopes is not null)
                {
                    await scopes
                        .MatchPublicScope(corePacket)
                        .Match(
                            none: () => Task.CompletedTask,
                            some: async name =>
                            {
                                packet.Scope = await database.TransportScopes.SingleOrDefaultAsync(
                                    row => row.Name == name,
                                    cancellationToken
                                ) ?? new TransportScope { Id = GuidV7.Create(clock), Name = name };
                                packet.ScopeResolutionStatus = ScopeResolutionStatus.Matched;
                            }
                        );
                }
                database.MeshPackets.Add(packet);
            }
            else
            {
                if (!packet.RawPacket.AsSpan().SequenceEqual(raw))
                {
                    throw new InvalidOperationException("Packet digest collision.");
                }
                // A protected advert may survive cleanup without its path. Serialize reuse
                // with retirement so a new hearing cannot lose the path it just assessed.
                if (
                    packet.Type == PacketType.Advert
                    && await database
                        .MeshPackets.Where(p => p.Id == packet.Id)
                        .ExecuteUpdateAsync(
                            set =>
                                set.SetProperty(p => p.RetentionDeferred, p => p.RetentionDeferred),
                            cancellationToken
                        ) == 0
                )
                {
                    return Either<IngestReportError, IngestReportResult>.Left(
                        new IngestReportError.ConcurrentCreation()
                    );
                }
                packet.Content = content;
            }
        }

        var reception = new MeshPacketReception
        {
            Id = input.ReceptionId,
            Observer = observer,
            Broker = broker,
            Packet = packet,
            PacketId = packet?.Id,
            Region = region,
            RegionCode = region.Code,
            ArrivedAt = Instant.FromDateTimeOffset(interpreted.Input.Context.ArrivedAt),
            HeardAt = null,
            Signal = new ReceptionSignal
            {
                Rssi = interpreted.Report.Rssi,
                Snr = interpreted.Report.Snr,
            },
            ReportTimestamp = new ReceptionReportTimestamp
            {
                Status = interpreted.Report.Timestamp.Status,
                Claim = interpreted.Report.Timestamp.Claim,
            },
            ReceptionIdentity = identity,
            RawPacket = raw,
            DecodeError = decodeError,
            Association = PacketAssociation.PublisherAssertedRx,
        };
        if (newObserver)
        {
            await ObserverNodes.AddObserverAsync(database, observer, clock, cancellationToken);
        }
        if (newBroker)
        {
            database.Brokers.Add(broker);
        }
        database.MeshPacketReceptions.Add(reception);

        try
        {
            await database.SaveChangesAsync(cancellationToken);
            var contentIdentity = Option
                .FromNullable(packet)
                .Select(storedPacket => new PacketContentIdentity(
                    storedPacket.Type,
                    storedPacket.Content.PayloadVersion,
                    [.. storedPacket.Content.PayloadHash]
                ));
            return new IngestReportResult(
                new IngestReportResult.Captured(reception.Id, contentIdentity)
                {
                    PublicMessage = publicMessage,
                    PacketNeedingAlias = packet is { DisplayAlias: null } ? packet.Id : null,
                    NewObserverId = newObserver ? observer.Id : null,
                }
            );
        }
        catch (DbUpdateException exception)
            when (IsConcurrentCreation(exception)
                || PostgresWriteErrors.NodeKeyConflict(exception)
                || PostgresWriteErrors.GroupAliasConflict(exception)
            )
        {
            return Either<IngestReportError, IngestReportResult>.Left(
                new IngestReportError.ConcurrentCreation()
            );
        }
    }

    private static string[]? CapturePathPrefixes(MeshCorePacket packet) =>
        packet.IsSupportedVersion
        && packet.IsSupportedPathWidth
        && packet.PacketType != PacketType.Trace
            ? Enumerable
                .Range(0, packet.PathCount)
                .Select(index =>
                    Convert.ToHexStringLower(
                        packet.Path.AsSpan(index * packet.PathWidth, packet.PathWidth)
                    )
                )
                .ToArray()
            : null;

    private static bool IsConcurrentCreation(DbUpdateException exception) =>
        PostgresWriteErrors.PublicUniqueViolation(exception)
            is
                ("observers", "ux_observers_key")
                or
                ("brokers", "ux_brokers_endpoint")
                or
                ("packets", "ux_packets_hash")
                or
                ("packets", "ux_packets_short_hash")
                or
                ("packet_receptions", "ux_receptions_identity")
                or
                ("transport_scopes", "IX_transport_scopes_Name")
                or
                ("packet_contents", "IX_packet_contents_Type_PayloadVersion_PayloadHash");
}
