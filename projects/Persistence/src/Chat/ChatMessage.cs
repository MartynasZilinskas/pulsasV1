using NodaTime;

namespace Pulsas.Persistence.Chat;

public class ChatMessage
{
    public required Guid Id { get; set; }
    public Guid ChannelId { get; set; }
    public Channel Channel { get; set; } = null!;
    public string? ClaimedSenderName { get; set; }
    public string? ClaimedSenderSearchName { get; set; }
    public required string Text { get; set; }
    public Instant SentAt { get; set; }
}
