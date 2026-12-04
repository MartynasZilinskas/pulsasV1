namespace Pulsas.PacketProcessing.Core.Chat;

public static class GroupTextSenderClaim
{
    public static string? Read(string text)
    {
        var colon = text.IndexOf(':');
        if (
            colon < 1
            || text.Length <= colon + 2
            || text[colon + 1] != ' '
            || text.AsSpan(colon + 2).IsWhiteSpace()
        )
        {
            return null;
        }

        var name = text[..colon];
        return name.AsSpan().Trim().Length == name.Length && !name.Any(char.IsControl)
            ? name
            : null;
    }
}
