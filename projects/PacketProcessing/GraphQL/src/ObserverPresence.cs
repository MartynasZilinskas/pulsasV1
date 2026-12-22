using NodaTime;
using Pulsas.PacketProcessing.Contracts.Paths;

namespace Pulsas.PacketProcessing.GraphQL;

internal static class ObserverPresence
{
    public static MeshObserverStatus Status(ObserverRow row, Instant now) =>
        row.LastStatusAt is null ? MeshObserverStatus.Unknown
        : row.OnlineSince is null ? MeshObserverStatus.Offline
        : row.LastStatusAt > Cutoff(now) ? MeshObserverStatus.Online
        : MeshObserverStatus.Stale;

    public static long? UptimeSeconds(ObserverRow row, Instant now) =>
        Status(row, now) is MeshObserverStatus.Online && row.OnlineSince is { } start
            ? Math.Max(0, (long)(now - start).TotalSeconds)
            : null;

    public static Instant Cutoff(Instant now) => now - ObserverRow.Freshness;
}
