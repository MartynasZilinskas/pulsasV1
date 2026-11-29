using Pulsas.PacketProcessing.Contracts.Chat;

namespace Pulsas.PacketProcessing.GraphQL;

public class MeshChannel(IMeshChannelReadManager.ChannelRow row) : IMeshChannelByIdResult
{
    [GraphQLType(typeof(NonNullType<IdType>))]
    public Guid Id => row.Id;
    public string Name => row.Name;
    public ChannelKind Kind => row.Kind;

    public Task<MeshChannelMessage?> GetLatestMessageAsync(
        MeshChannelLatestMessageByChannelIdDataLoader loader,
        CancellationToken cancellationToken
    ) => loader.LoadAsync(Id, cancellationToken);
}
