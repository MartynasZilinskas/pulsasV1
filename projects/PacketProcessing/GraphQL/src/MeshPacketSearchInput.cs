using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;

namespace Pulsas.PacketProcessing.GraphQL;

public record MeshPacketSearchInput(string Term)
{
    internal PacketSearch Normalize()
    {
        var term = Term.Trim();
        if (term.Length is < 1 or > 200 || term.Contains('\0'))
        {
            throw Error("INVALID_INPUT", "Packet search requires 1–200 characters without NUL.");
        }

        return new(term);
    }
}
