using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using NodaTime;
using Pulsas.MeshCore.Packets;
using static Pulsas.PacketProcessing.Contracts.Paths.IReceptionBrowserManager;
using static Pulsas.PacketProcessing.GraphQL.ReceptionBrowserCursor;

namespace Pulsas.PacketProcessing.GraphQL;

public record MeshPacketReceptionFilterInput(
    [property: GraphQLType(typeof(ListType<NonNullType<IdType>>))]
        IReadOnlyList<string>? ObserverIds,
    IReadOnlyList<string>? RegionCodes,
    IReadOnlyList<LegacyPacketType>? PacketTypes,
    Instant? ArrivedFrom,
    Instant? ArrivedTo,
    MeshForwardingInput? Forwarding = null
);

public record MeshForwardingInput(
    [property: GraphQLType(typeof(NonNullType<IdType>))] string NodeId,
    MeshForwardingKind Kind,
    string? ScopeKey
);

public enum MeshForwardingKind
{
    All,
    NonAdvert,
    Advert,
}

[GraphQLName("MeshObserverFilterInput")]
public record ObserverFilterInput(string? Name, bool? Online);

internal record ReceptionBrowserFilter(
    ImmutableArray<Guid> Observers,
    ImmutableArray<string> Regions,
    ImmutableArray<PacketType> Types,
    string? From,
    string? To,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        ForwardingFilter? Forwarding = null
)
{
    internal static ReceptionBrowserFilter FromInput(MeshPacketReceptionFilterInput? input)
    {
        if (input is { ArrivedFrom: { } from, ArrivedTo: { } to } && from >= to)
        {
            throw Error("INVALID_INPUT", "The arrival range must be increasing.");
        }

        // Keep cursor payloads bounded even with repeated or multibyte filter values.
        if (
            input?.ObserverIds?.Count > 100
            || input?.RegionCodes?.Count > 100
            || input?.PacketTypes?.Count > 100
            || input?.RegionCodes is { } regions
                && (
                    regions.Any(string.IsNullOrEmpty)
                    || JsonSerializer.Serialize(regions).Length > 1400
                )
        )
        {
            throw Error("INVALID_INPUT", "The reception filter is invalid or too large.");
        }

        return new(
            [
                .. (input?.ObserverIds ?? [])
                    .Select(value =>
                        Guid.TryParse(value, out var id)
                            ? id
                            : throw Error("INVALID_INPUT", "Expected an observer UUID.")
                    )
                    .Distinct()
                    .Order(),
            ],
            [
                .. (input?.RegionCodes ?? [])
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal),
            ],
            [.. (input?.PacketTypes ?? []).Select(type => (PacketType)type).Distinct().Order()],
            input?.ArrivedFrom is { } lower ? Format(lower) : null,
            input?.ArrivedTo is { } upper ? Format(upper) : null,
            input?.Forwarding is { } forwarding ? Normalize(forwarding) : null
        );
    }

    private static ForwardingFilter Normalize(MeshForwardingInput input)
    {
        var key = input.ScopeKey;
        if (
            !Guid.TryParse(input.NodeId, out var nodeId)
            || (
                key is not (null or "unscoped")
                && !key.StartsWith('#')
                && !(
                    key.Length == 9
                    && key.StartsWith("code:", StringComparison.Ordinal)
                    && key != "code:0000"
                    && key.AsSpan(5).IndexOfAnyExcept("0123456789ABCDEF") < 0
                )
            )
        )
        {
            throw Error("INVALID_INPUT", "Expected a node UUID and optional public scope key.");
        }
        return new(
            nodeId,
            input.Kind switch
            {
                MeshForwardingKind.Advert => ForwardingKind.Advert,
                MeshForwardingKind.NonAdvert => ForwardingKind.NonAdvert,
                _ => ForwardingKind.All,
            },
            key
        );
    }

    internal string EncodeScope() => JsonSerializer.Serialize(this);

    internal ReceptionFilter ToFilter() =>
        new(
            Observers,
            Regions,
            Types,
            From is null ? null : Parse(From),
            To is null ? null : Parse(To)
        )
        {
            Forwarding = Forwarding,
        };
}
