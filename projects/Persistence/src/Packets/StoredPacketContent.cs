using NodaTime;
using Pulsas.MeshCore.Packets;
using Pulsas.MeshCore.Payloads.Adverts;
using Pulsas.PacketProcessing.Contracts.Processing;
using Pulsas.Persistence.Chat;

namespace Pulsas.Persistence.Packets;

public class StoredPacketContent
{
    public required Guid Id { get; set; }
    public bool RetentionDeferred { get; set; }

    // Historical rows are not backfilled. New content is issued a code before insertion.
    public string? DisplayAlias { get; init; }
    public PacketType Type { get; set; }
    public short PayloadVersion { get; set; }
    public required byte[] PayloadHash { get; set; }
    public required byte[] Payload { get; set; }
    public PacketPayloadFactsDto? PayloadFacts { get; set; }
    public string? VerifiedAdvertKey { get; set; }
    public string? VerifiedAdvertName { get; set; }
    public AdvertSignatureVerification SignatureVerification { get; set; } = new();
    public string? AdvertRejection { get; set; }
    public string? GroupTextNoMatchRevision { get; set; }
    public Guid? ChatMessageId { get; set; }
    public ChatMessage? ChatMessage { get; set; }
    public ICollection<PacketContentTag> Tags { get; set; } = [];
}

public record AdvertSignatureVerification
{
    public AdvertSignatureStatus Status { get; init; } = AdvertSignatureStatus.NotChecked;
    public AdvertSignatureErrorKind? FailureReason { get; init; }
    public Instant? CheckedAt { get; init; }
}
