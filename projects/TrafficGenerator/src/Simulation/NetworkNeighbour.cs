namespace Pulsas.TrafficGenerator.Simulation;

// Entries in a node's ordered neighbour list are outgoing, not reciprocal.
public record NetworkNeighbour(
    string NodeId,
    int DelayMilliseconds = 0,
    int? Rssi = -86,
    double? Snr = 9.8,
    double Loss = 0,
    int JitterMilliseconds = 0,
    double FadePerRound = 0,
    int InterferenceEvery = 0
)
{
    internal (int Delay, int? Rssi, double? Snr)? Receive(Random random, int round)
    {
        var interference = InterferenceEvery > 0 && (round + 1) % InterferenceEvery == 0;
        if (random.NextDouble() < Loss + (interference ? 0.3 : 0))
        {
            return null;
        }
        var change =
            random.Next(-4, 5) - Math.Min(60, FadePerRound * round) - (interference ? 12 : 0);
        var delay = DelayMilliseconds + random.Next(JitterMilliseconds + 1);
        return (
            delay,
            Rssi is int r ? Math.Clamp(r + (int)change, -127, 0) : null,
            Snr is double s ? Math.Round(Math.Clamp(s + change * .5, -21, 15), 2) : null
        );
    }

    public static (NetworkNeighbour FromFirst, NetworkNeighbour FromSecond) Reciprocal(
        string first,
        string second,
        int delayMilliseconds = 0
    ) => (new(second, delayMilliseconds), new(first, delayMilliseconds));
}
