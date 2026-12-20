using System.Collections.Immutable;
using NodaTime;
using Pulsas.MeshCore.Packets;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;

namespace Pulsas.PacketProcessing.Contracts.Paths;

public interface IMeshPacketGroupReadManager
{
    Task<History> ReadHistoryAsync(HistoryRequest request, CancellationToken cancellationToken);
    Task<ImmutableHashSet<Guid>> ReadMatchingIdsAsync(
        ReceptionFilter filter,
        Guid[] ids,
        CancellationToken cancellationToken
    );
    Task<ImmutableArray<HistogramCount>> ReadHistogramAsync(
        ReceptionFilter filter,
        Instant from,
        Instant to,
        long intervalSeconds,
        CancellationToken cancellationToken
    );
    Task<ImmutableArray<PathRow>> ReadPathsAsync(
        EvidencePage page,
        CancellationToken cancellationToken
    );
    Task<ImmutableArray<RegionCount>> ReadRegionsAsync(
        EvidencePage page,
        CancellationToken cancellationToken
    );
    Task<ImmutableArray<ObserverCount>> ReadObserversAsync(
        EvidencePage page,
        CancellationToken cancellationToken
    );
    Task<ImmutableArray<ReceptionEvidence>> ReadReceptionsAsync(
        EvidencePage page,
        CancellationToken cancellationToken
    );

    public record HistoryRequest(
        ReceptionFilter Filter,
        int Limit,
        GroupPosition? Boundary = null,
        bool Backward = false,
        Guid? AroundReceptionId = null,
        Guid[]? GroupIds = null
    );

    public record GroupPosition(Instant Time, int Kind, Guid Id);

    public record History(ImmutableArray<HistoryRow> Rows, bool HasOppositePage);

    public record HistoryRow(
        GroupPosition Position,
        ReadReceptionResult First,
        string? DisplayAlias,
        Summary? Matching,
        Summary? Full
    );

    public record Summary(
        Instant FirstArrivedAt,
        Instant LastArrivedAt,
        Guid FirstReceptionId,
        long ReceptionCount,
        long PathCount,
        long UnknownPathReceptionCount,
        long PossibleRepeatCount,
        long ObserverCount,
        ObserverRow? SingleObserver,
        long RegionCount,
        ImmutableArray<string> FirstRegionCodes,
        ImmutableArray<RouteType> RouteTypes
    );

    public record EvidencePage(
        Guid GroupId,
        ReceptionFilter Filter,
        bool Full,
        int Limit,
        string? AfterKey,
        Position? After,
        string? PathKey = null,
        Guid? ReceptionId = null
    );

    public record PathRow(
        string Key,
        PathEvidence? Path,
        long ReceptionCount,
        long PossibleRepeatCount
    );

    public record PathEvidence(
        PathAssessmentKind Kind,
        short Width,
        string[]? Prefixes,
        int? ProgressLength
    );

    public record RegionCount(
        RegionRow Region,
        long ReceptionCount,
        Guid FirstReceptionId,
        Instant FirstArrivedAt
    );

    public record ObserverCount(
        ObserverRow Observer,
        long ReceptionCount,
        long PossibleRepeatCount
    );

    public record ReceptionEvidence(
        ReadReceptionResult Reception,
        string PathKey,
        bool MatchesSelection,
        bool MatchesWire,
        bool PossibleRepeat,
        long? ObserverPathReceptionCount
    );
}
