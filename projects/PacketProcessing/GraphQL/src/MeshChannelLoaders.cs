using System.Collections.Immutable;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Contracts.Paths;
using static Pulsas.PacketProcessing.Contracts.Chat.IMeshChannelReadManager;

namespace Pulsas.PacketProcessing.GraphQL;

internal static class MeshChannelLoaders
{
    [DataLoader]
    public static async Task<Dictionary<Guid, MeshChannel>> GetMeshChannelByIdAsync(
        IReadOnlyList<Guid> ids,
        IMeshChannelReadManager reads,
        CancellationToken cancellationToken
    ) =>
        (await reads.ReadPublicChannelsByIdAsync(ids, cancellationToken)).ToDictionary(
            row => row.Id,
            row => new MeshChannel(row)
        );

    [DataLoader]
    public static async Task<Dictionary<Guid, MeshChannelMessage>> GetMeshChannelMessageByIdAsync(
        IReadOnlyList<Guid> ids,
        IMeshChannelReadManager reads,
        CancellationToken cancellationToken
    ) =>
        (await reads.ReadPublicMessagesByIdAsync(ids, cancellationToken)).ToDictionary(
            row => row.Id,
            row => new MeshChannelMessage(row)
        );

    [DataLoader]
    public static async Task<
        Dictionary<Guid, MeshChannelMessage>
    > GetMeshChannelLatestMessageByChannelIdAsync(
        IReadOnlyList<Guid> ids,
        IMeshChannelReadManager reads,
        CancellationToken cancellationToken
    ) =>
        (await reads.ReadLatestMessagesAsync(ids, cancellationToken)).ToDictionary(
            row => row.ChannelId,
            row => new MeshChannelMessage(row)
        );

    [DataLoader]
    public static async Task<
        Dictionary<MessagePage, ImmutableArray<MessageRow>>
    > GetMeshChannelMessagesByPageAsync(
        IReadOnlyList<MessagePage> pages,
        IMeshChannelReadManager reads,
        CancellationToken cancellationToken
    )
    {
        var result = (await reads.ReadMessagesAsync(pages, cancellationToken)).ToLookup(row =>
            row.PageIndex
        );
        return pages
            .Select((page, index) => (page, index))
            .ToDictionary(
                item => item.page,
                item => result[item.index].Select(row => row.Message).ToImmutableArray()
            );
    }

    [DataLoader]
    public static async Task<
        Dictionary<ReceptionPage, MeshChannelReceptionPageResult>
    > GetMeshChannelReceptionsByPageAsync(
        IReadOnlyList<ReceptionPage> pages,
        IMeshChannelReadManager reads,
        IReceptionReadManager receptionReads,
        CancellationToken cancellationToken
    )
    {
        var raw = await reads.ReadReceptionsAsync(pages, cancellationToken);
        var totals = await reads.ReadReceptionCountsAsync(
            pages.Select(page => page.MessageId).Distinct().ToArray(),
            cancellationToken
        );
        var totalsByMessage = totals.ToDictionary(row => row.MessageId, row => row.Count);
        var ids = raw.Select(row => row.Id).Distinct().ToArray();
        var projected = await receptionReads.ReadReceptionsByIdAsync(ids, cancellationToken);
        var byId = projected.ToDictionary(row => row.Id, row => new MeshPacketReception(row));
        var rowsByPage = raw.ToLookup(row => row.PageIndex);
        return pages
            .Select((page, index) => (page, index))
            .ToDictionary(
                item => item.page,
                item => new MeshChannelReceptionPageResult(
                    [
                        .. rowsByPage[item.index]
                            .Select(row => byId.GetValueOrDefault(row.Id))
                            .OfType<MeshPacketReception>(),
                    ],
                    totalsByMessage.GetValueOrDefault(item.page.MessageId)
                )
            );
    }
}

public record MeshChannelReceptionPageResult(
    ImmutableArray<MeshPacketReception> Receptions,
    long TotalCount
);
