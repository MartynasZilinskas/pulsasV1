const from = "2026-11-20T14:00:00Z";
const to = "2026-11-21T14:00:00Z";

export const emptyPacketHistogram = {
    from,
    to,
    sampledAt: null,
    isSnapshot: true,
    nextRefreshCursor: null,
    buckets: [{ from, to, packetTypes: [] }],
};
