using Funcky.Monads;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NodaTime;
using Pulsas.PacketProcessing.Contracts.Analytics;
using Pulsas.PacketProcessing.Core.Analytics;
using Pulsas.PacketProcessing.Core.Nodes;
using Pulsas.PacketProcessing.Core.Paths;
using Pulsas.Persistence;
using static Pulsas.PacketProcessing.Contracts.Nodes.IIdentityPolicyManager;

internal static class IdentityCommand
{
    internal static async Task<int> RunAsync(
        string[] args,
        IConfiguration configuration,
        string connectionString,
        CancellationToken cancellationToken
    )
    {
        var confirmation = Option<string>.None;
        if (args is [.., "--confirm", var key])
        {
            confirmation = Option.Some(key);
            args = args[..^2];
        }
        var deletion = args is ["delete" or "delete-and-block", _];
        if (
            !deletion
            && (
                args.Length < 2
                || !Enum.GetNames<Operation>().Contains(args[0], StringComparer.OrdinalIgnoreCase)
            )
        )
        {
            return Usage();
        }

        var action = deletion ? default : Enum.Parse<Operation>(args[0], true);
        Request? request = args switch
        {
            [_, var target] => new(action, target),
            [_, var target, var id] when Guid.TryParseExact(id, "D", out var sample) => new(
                action,
                target,
                sample
            ),
            [_, var target, var id, var index]
                when Guid.TryParseExact(id, "D", out var reception)
                    && short.TryParse(index, out var position) => new(
                action,
                target,
                reception,
                position
            ),
            _ => null,
        };
        if (request == null)
        {
            return Usage();
        }

        await using var services = new ServiceCollection()
            .AddDbContextFactory<TrackingDbContext>(options =>
                TrackingDatabase.Configure(options, connectionString)
            )
            .BuildServiceProvider();
        var factory = services.GetRequiredService<IDbContextFactory<TrackingDbContext>>();
        var retention = new HistoryRetention(
            configuration[HistoryRetention.DetailKey],
            configuration[HistoryRetention.TotalKey]
        );
        var policy = HopPrefixPolicy.Read(configuration[HopPrefixPolicy.ConfigurationKey]);
        if (deletion)
        {
            var removal = new IdentityDeletionManager(
                factory,
                new TrafficCompactionManager(factory, retention, policy),
                NodeLifecycleConfiguration.Read(k => configuration[k]),
                new(configuration["Deletion:BackupHandling"]),
                SystemClock.Instance
            );
            Console.WriteLine(
                "Application stores only. A retained block keeps the full key. Expired statistics cannot be reconstructed. Backups must expire and restores must reapply removals before use."
            );
            var outcome = await removal.DeleteAsync(
                new(args[1], args[0] == "delete-and-block", confirmation),
                cancellationToken
            );
            return outcome.Match(
                left: failure =>
                {
                    Console.Error.WriteLine(failure.Reason);
                    return 2;
                },
                right: report =>
                {
                    Console.WriteLine(report.Applied ? "Applied" : "Preview only");
                    Console.WriteLine(report);
                    return report.Blocker == null ? 0 : 2;
                }
            );
        }
        var manager = new IdentityPolicyManager(
            factory,
            new TrafficCompactionManager(factory, retention, policy),
            SystemClock.Instance
        );
        var result = await manager.RunAsync(request, confirmation, cancellationToken);
        return result.Match(
            left: error =>
            {
                Console.Error.WriteLine(error.Reason);
                return 2;
            },
            right: report =>
            {
                Console.WriteLine(confirmation == Option<string>.None ? "Preview only" : "Applied");
                Console.WriteLine(report);
                Console.WriteLine(
                    "PrunedHours is database-wide. Pruned or expired history cannot be reconstructed. Open or unfinished hours await compaction."
                );
                return 0;
            }
        );
    }

    private static int Usage()
    {
        Console.Error.WriteLine("identity {delete|delete-and-block} KEY [--confirm PREVIEW]");
        Console.Error.WriteLine(
            "identity {exclude|include|block|unblock|recalculate|removeSample|invalidateHop} KEY [SAMPLE_ID | RECEPTION_ID POSITION] [--confirm KEY]"
        );
        return 2;
    }
}
