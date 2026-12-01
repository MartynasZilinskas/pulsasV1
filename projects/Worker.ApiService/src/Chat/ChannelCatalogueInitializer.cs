using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.Persistence;
using static Pulsas.PacketProcessing.Contracts.Chat.IChannelCatalogueManager;

namespace Pulsas.Worker.ApiService.Chat;

// Awaited before queue consumers start; this Worker configuration is the catalogue authority.
public class ChannelCatalogueInitializer(IServiceScopeFactory scopes) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // A simultaneous startup can create the same channel first. Reconcile from a fresh scope.
        var error = await ReconcileAsync(cancellationToken);
        if (error is ReconcileChannelsError.ConcurrentChannelCreation)
        {
            error = await ReconcileAsync(cancellationToken);
        }
        if (error is not null)
        {
            throw new InvalidOperationException(
                $"Channel catalogue initialization failed: {error}."
            );
        }
    }

    private async Task<ReconcileChannelsError?> ReconcileAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TrackingDbContext>();
        await using var transaction = await database.Database.BeginTransactionAsync(
            cancellationToken
        );
        var result = await scope
            .ServiceProvider.GetRequiredService<IChannelCatalogueManager>()
            .ReconcileChannelsAsync(cancellationToken);
        return await result.Match(
            left: error => Task.FromResult<ReconcileChannelsError?>(error),
            right: async _ =>
            {
                await transaction.CommitAsync(cancellationToken);
                return null;
            }
        );
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
