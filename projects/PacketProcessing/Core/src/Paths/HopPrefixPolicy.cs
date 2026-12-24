namespace Pulsas.PacketProcessing.Core.Paths;

public record HopPrefixPolicy
{
    public const string ConfigurationKey = "Paths:MinimumHopPrefixBytes";

    public HopPrefixPolicy(int minimumBytes = 2)
    {
        MinimumBytes = minimumBytes is >= 1 and <= 3
            ? minimumBytes
            : throw new InvalidOperationException($"{ConfigurationKey} must be 1, 2 or 3.");
    }

    public int MinimumBytes { get; }

    public static HopPrefixPolicy Read(string? value) =>
        value is null ? new() : new(int.TryParse(value, out var minimum) ? minimum : 0);
}
