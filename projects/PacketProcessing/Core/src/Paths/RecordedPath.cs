using System.Text.RegularExpressions;
using Pulsas.MeshCore.Packets;
using Pulsas.Persistence.Receptions;

namespace Pulsas.PacketProcessing.Core.Paths;

// Group evidence and traffic distributions must agree on missing or malformed historical paths.
internal class RecordedPath
{
    public required MeshPacketReception Reception { get; init; }
    public required string Sequence { get; init; }
    public int? Length { get; init; }
    public bool Trace { get; init; }
    public bool Flood { get; init; }
    public bool Supported { get; init; }

    public static IQueryable<RecordedPath> Project(IQueryable<MeshPacketReception> rows) =>
        from r in rows
        let p = r.Packet!
        let width = p.PathPrefixWidth
        let trace = p.Type == PacketType.Trace
        let length = trace ? (int?)p.TraceProgressLength : p.PathPrefixes!.Length
        let sequence = trace ? "" : string.Join("!", p.PathPrefixes!)
        select new RecordedPath
        {
            Reception = r,
            Sequence = sequence,
            Length = length,
            Trace = trace,
            Flood = p.RouteType == RouteType.Flood || p.RouteType == RouteType.TransportFlood,
            Supported =
                p.Content.PayloadVersion == MeshCorePacket.SupportedPayloadVersion
                && width >= 1
                && width <= 3
                && length >= 0
                && length <= 63
                && length * width <= PacketCodec.MaximumPathLength
                && (
                    trace
                    || (
                        p.PathPrefixes != null
                        && (
                            length == 0
                            || (
                                sequence.Length == length * (2 * width + 1) - 1
                                && Regex.IsMatch(
                                    sequence,
                                    "^([0-9a-f]{"
                                        + (2 * width).ToString()
                                        + "}!)*[0-9a-f]{"
                                        + (2 * width).ToString()
                                        + "}$"
                                )
                            )
                        )
                    )
                ),
        };
}
