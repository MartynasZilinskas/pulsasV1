using Pulsas.PacketProcessing.Core.Paths;

namespace Pulsas.Gateway.ApiService;

internal record AdvertPrefixPolicy(int? MinimumBytes)
{
    internal static AdvertPrefixPolicy Read(IConfiguration configuration)
    {
        const string key = "Gateway:MinimumAdvertPrefixBytes";
        var setting = configuration.GetSection(key);
        if (!setting.Exists())
        {
            return new(MinimumBytes: null);
        }
        if (!int.TryParse(setting.Value, out var minimum) || minimum is < 1 or > 3)
        {
            throw new InvalidOperationException($"{key} must be 1, 2 or 3.");
        }
        return new(minimum);
    }
}

[ExtendObjectType(OperationTypeNames.Query)]
internal class AdvertPrefixPolicyQuery
{
    [GraphQLDescription("Community minimum advert prefix length in bytes, or null when unset.")]
    public int? GetMinimumAdvertPrefixBytes([Service] AdvertPrefixPolicy policy) =>
        policy.MinimumBytes;

    [GraphQLDescription(
        "Minimum prefix length for hop identity matching, in bytes. Independent of advert validation."
    )]
    public int GetMinimumHopPrefixBytes([Service] HopPrefixPolicy policy) => policy.MinimumBytes;
}
