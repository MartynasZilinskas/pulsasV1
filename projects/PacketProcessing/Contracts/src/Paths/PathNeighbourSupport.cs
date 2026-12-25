namespace Pulsas.PacketProcessing.Contracts.Paths;

// Aggregated credit for one directed relationship. Repeated observations of the
// same relationship share a count: the stored snapshot never grows with history.
// The endpoints are the anchors used at assessment time, so later catalogue
// changes cannot rewrite history.
public record PathNeighbourSupport(
    string FromKey,
    string ToKey,
    PathNeighbourSupportBasis Basis,
    PathNeighbourSupportSide Side,
    int Count
);
