using HotChocolate.CostAnalysis.Types;
using NodaTime;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionReadManager;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;

namespace Pulsas.PacketProcessing.GraphQL;

public class MeshPacketReception(ReadReceptionResult row)
    : IMeshPacketReceptionByIdResult,
        IMeshPacketGroupRow
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => row.Id;
    public Instant ArrivedAt => row.ArrivedAt;
    public Instant? HeardAt => row.HeardAt;
    public int? Rssi => row.Rssi;
    public double? Snr => row.Snr;

    [GraphQLType(typeof(IdType))]
    public Guid? PacketId => row.PacketId;

    [GraphQLType(typeof(IdType))]
    public Guid? SharedPayloadId => row.Details?.Packet?.ContentId;

    public Broker? Broker => row.Details?.Broker is { } broker ? new(broker.Id, broker.Name) : null;

    public Region? Region => row.Details?.Region is { } region ? Region.From(region) : null;

    public Observer? GetObserver([Service] IClock clock) =>
        row.Details?.Observer is { } observer
            ? Observer.From(observer, clock.GetCurrentInstant())
            : null;

    public IPacketResult Packet => MeshPacket.From(row.Details?.Packet);

    [Cost(15000)]
    [GraphQLDescription("The stored point-in-time result, or null if no assessment was recorded.")]
    public async Task<ReceptionPathAssessment?> GetPathAssessmentAsync(
        [Service] PathAssessmentByReceptionIdDataLoader assessments,
        CancellationToken cancellationToken
    )
    {
        // Load the whole guarded snapshot by ID; selection-specific loaders would split the cache.
        var assessment = await assessments.LoadAsync(Id, cancellationToken);
        return assessment?.Result.Match(
            left: error =>
                throw (
                    error switch
                    {
                        ReadPathAssessmentError.SnapshotTooLarge => Error(
                            "PATH_ASSESSMENT_TOO_LARGE",
                            "The stored path assessment exceeds the Gateway read limit."
                        ),
                        ReadPathAssessmentError.InvalidSnapshot invalid =>
                            new InvalidOperationException(
                                "The stored path assessment could not be read.",
                                invalid.Cause
                            ),
                        null => new InvalidOperationException(
                            "Uninitialized path assessment read error."
                        ),
                    }
                ),
            right: result => new ReceptionPathAssessment(result)
        );
    }
}
