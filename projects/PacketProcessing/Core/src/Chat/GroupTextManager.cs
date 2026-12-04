using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.GroupText;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.Persistence;
using Pulsas.Persistence.Chat;
using static Pulsas.PacketProcessing.Contracts.Chat.IGroupTextManager;

namespace Pulsas.PacketProcessing.Core.Chat;

public class GroupTextManager(
    TrackingDbContext database,
    ImmutableArray<ConfiguredChannel> channels,
    IClock clock,
    string? explicitKeyRevision = null
) : IGroupTextManager
{
    private readonly string? matchingRevision = MatchRevision(channels, explicitKeyRevision);

    public async Task<
        Either<ProcessGroupTextError, Option<AddedPublicMessage>>
    > ProcessGroupTextAsync(ProcessGroupTextInput input, CancellationToken cancellationToken)
    {
        var reception = await database
            .MeshPacketReceptions.Include(item => item.Packet)
                .ThenInclude(packet => packet!.Content)
            .SingleOrDefaultAsync(item => item.Id == input.ReceptionId, cancellationToken);
        if (reception?.Packet is not { } packet)
        {
            return Either<ProcessGroupTextError, Option<AddedPublicMessage>>.Left(
                ProcessGroupTextError.ReceptionPacketNotFound
            );
        }
        if (
            packet.Type != PacketType.GroupText
            || packet.Content.PayloadVersion != MeshCorePacket.SupportedPayloadVersion
        )
        {
            return Option<AddedPublicMessage>.None;
        }
        // A successful match belongs to this exact encoding and its original channel.
        // A miss has no association to retain and may be reconsidered on a new handoff.
        if (packet.Content.ChatMessageId is not null)
        {
            return Option<AddedPublicMessage>.None;
        }
        await ChatContentLock.AcquireAsync(database, packet.ContentId, cancellationToken);
        await database.Entry(packet.Content).ReloadAsync(cancellationToken);
        if (packet.Content.ChatMessageId is not null)
        {
            return Option<AddedPublicMessage>.None;
        }
        if (
            matchingRevision is not null
            && packet.Content.GroupTextNoMatchRevision == matchingRevision
        )
        {
            return Option<AddedPublicMessage>.None;
        }

        var decoded = new List<(ConfiguredChannel Channel, GroupTextMessage Message)>();
        foreach (var channel in channels)
        {
            using var key = channel.CreateKey();
            GroupTextCodec
                .Decode(packet.Content.Payload, key)
                .Switch(left: _ => { }, right: message => decoded.Add((channel, message)));
        }
        // Multiple successful descriptors are ambiguous, even if they share a key.
        if (decoded.Count != 1)
        {
            if (matchingRevision is not null)
            {
                packet.Content.GroupTextNoMatchRevision = matchingRevision;
                await database.SaveChangesAsync(cancellationToken);
            }
            return Option<AddedPublicMessage>.None;
        }

        var (configured, text) = decoded[0];
        var possibleChannels = await database
            .Channels.Where(row => row.Kind == configured.Kind)
            .ToListAsync(cancellationToken);
        var channelRow = possibleChannels.SingleOrDefault(row =>
            configured.Kind switch
            {
                ChannelKind.StandardPublic => true,
                ChannelKind.Hashtag => row.Name == configured.Name,
                ChannelKind.ExplicitKey => string.Equals(
                    row.ConfigurationId,
                    configured.ConfigurationId,
                    StringComparison.OrdinalIgnoreCase
                ),
                _ => false,
            }
        );
        if (
            channelRow is not { Active: true }
            || channelRow.Public != configured.Public
            || channelRow.Name != configured.Name
        )
        {
            return Either<ProcessGroupTextError, Option<AddedPublicMessage>>.Left(
                ProcessGroupTextError.MissingChannel
            );
        }

        var sender = channelRow.Public ? GroupTextSenderClaim.Read(text.Text) : null;
        var message = new ChatMessage
        {
            Id = GuidV7.Create(clock),
            Channel = channelRow,
            ClaimedSenderName = sender,
            ClaimedSenderSearchName = sender is null ? null : PacketSearchValues.FoldName(sender),
            Text = text.Text,
            SentAt = Instant.FromUnixTimeSeconds(text.Timestamp),
        };
        packet.Content.ChatMessage = message;
        packet.Content.GroupTextNoMatchRevision = null;
        await database.SaveChangesAsync(cancellationToken);
        return channelRow.Public
            ? Option.Some(new AddedPublicMessage(channelRow.Id, message.Id))
            : Option<AddedPublicMessage>.None;
    }

    private static string? MatchRevision(
        ImmutableArray<ConfiguredChannel> channels,
        string? explicitKeyRevision
    )
    {
        if (
            explicitKeyRevision is null
            && channels.Any(channel => channel.Kind == ChannelKind.ExplicitKey)
        )
        {
            // Without a non-secret key revision, do not persist a miss that could hide a later match.
            return null;
        }

        var descriptors = channels
            .Select(channel =>
                JsonSerializer.Serialize(
                    new
                    {
                        channel.Kind,
                        channel.Name,
                        channel.ConfigurationId,
                    }
                )
            )
            .Order(StringComparer.Ordinal);
        var revision = JsonSerializer.Serialize(
            new { ExplicitKeyRevision = explicitKeyRevision, Channels = descriptors }
        );
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(revision)));
    }
}
