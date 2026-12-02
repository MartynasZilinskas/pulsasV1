namespace Pulsas.Gateway.ApiService;

[ExtendObjectType(OperationTypeNames.Query)]
internal class MapConfigurationQuery
{
    [GraphQLDescription("The configured initial map center, or null when none is configured.")]
    public MapCenter? GetInitialMapCenter([Service] MapConfiguration configuration) =>
        configuration.InitialCenter;
}
