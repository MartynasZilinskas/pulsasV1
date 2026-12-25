using System.Collections.Immutable;
using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

public interface ITrafficCompactionManager
{
    record Run(Instant Now);

    record Hour(Instant Start, Instant Now);

    enum Outcome
    {
        Completed,
        AwaitingProcessing,
        NoEvidence,
        AlreadyPruned,
        Open,
    }

    Task<ImmutableArray<Instant>> PendingAsync(Run run, CancellationToken cancellationToken);

    Task BackfillLoopsAsync(Run run, CancellationToken cancellationToken);

    /// <summary>
    /// Complete, retained, unpruned hours whose observer rows still lack quality detail.
    /// </summary>
    Task<ImmutableArray<Instant>> PendingQualityAsync(Run run, CancellationToken cancellationToken);

    /// <summary>
    /// Fills missing quality detail for one legacy hour without replacing published totals.
    /// Returns false when the hour is no longer eligible.
    /// </summary>
    Task<bool> BackfillQualityAsync(Hour hour, CancellationToken cancellationToken);

    /// <summary>
    /// Complete, retained, unpruned hours whose directed-link detail was never written.
    /// </summary>
    Task<ImmutableArray<Instant>> PendingLinksAsync(Run run, CancellationToken cancellationToken);

    /// <summary>
    /// Writes directed-link detail for one legacy hour without replacing published totals.
    /// Returns false when the hour is no longer eligible.
    /// </summary>
    Task<bool> BackfillLinksAsync(Hour hour, CancellationToken cancellationToken);

    Task<Outcome> CompactAsync(Hour hour, CancellationToken cancellationToken);
    Task<int> ExpireAsync(Run run, CancellationToken cancellationToken);
}
