namespace Pulsas.PacketProcessing.GraphQL;

[GraphQLName("MeshObserverNotFoundError")]
public record ObserverNotFoundError : IObserverActivitySummaryResult
{
    public string Message => "No observer has that ID.";
}
