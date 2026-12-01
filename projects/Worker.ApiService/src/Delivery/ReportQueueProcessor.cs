using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgmq;
using Npgsql;
using Pulsas.MeshCore.Packets;
using Pulsas.PacketProcessing.Contracts.Chat;
using Pulsas.PacketProcessing.Contracts.Ingestion;
using Pulsas.PacketProcessing.Contracts.Nodes;
using Pulsas.PacketProcessing.Contracts.Paths;
using Pulsas.PacketProcessing.Contracts.Reports;
using Pulsas.PacketProcessing.Core.Interpretation;
using Pulsas.Persistence;
using static Pulsas.PacketProcessing.Contracts.Chat.IGroupTextManager;
using static Pulsas.PacketProcessing.Contracts.Ingestion.IReportIngestionManager;
using static Pulsas.PacketProcessing.Contracts.Nodes.IAdvertNodeManager;
using static Pulsas.Worker.ApiService.Delivery.IReportReceiver;

namespace Pulsas.Worker.ApiService.Delivery;

// Delivery owns the transaction, retry state and terminal evidence; managers make one attempt.
public class ReportQueueProcessor(
    TrackingDbContext database,
    IReportIngestionManager ingestion,
    IAdvertNodeManager nodes,
    IGroupTextManager groupText,
    IOptions<ReportDeliveryOptions> options,
    ILogger<ReportQueueProcessor> logger,
    IPathAssessmentManager paths,
    IPacketPayloadManager payloads
) : IReportQueueProcessor
{
    private union WorkIssue(
        WorkIssue.RetryableFailure,
        WorkIssue.TerminalFailure,
        WorkIssue.CompletedAdvertRejection
    )
    {
        public record RetryableFailure(string Reason);

        public record TerminalFailure(string Reason);

        public record CompletedAdvertRejection(string Reason);
    }

    public async Task<bool> ProcessNextAsync(string queueName, CancellationToken cancellationToken)
    {
        if (queueName != options.Value.IngestionQueue && queueName != options.Value.ContentQueue)
        {
            throw new ArgumentOutOfRangeException(nameof(queueName));
        }
        await database.Database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var connection = (NpgsqlConnection)database.Database.GetDbConnection();
        var queue = new NpgmqClient(connection);
        var history = new ReportQueueHistory(connection, queue, options.Value);
        var message =
            queueName == options.Value.ContentQueue
                ? (
                    await queue.ReadGroupedHeadAsync<string>(queueName, 0, 1, cancellationToken)
                ).SingleOrDefault()
                : await queue.ReadAsync<string>(queueName, 0, cancellationToken);
        if (message is null)
        {
            return false;
        }

        // Claim/read count survives work rollback, so poison messages cannot retry forever.
        await transaction.CreateSavepointAsync("delivery_work", cancellationToken);
        string? quarantinedReason = null;
        var completingAdvertRejection = false;
        WorkIssue? issue;
        try
        {
            issue =
                queueName == options.Value.IngestionQueue
                    ? await IngestAsync(queue, message.Message!, cancellationToken)
                    : await ProcessContentAsync(message.Message!, cancellationToken);
            switch (issue)
            {
                case WorkIssue.CompletedAdvertRejection rejection:
                    completingAdvertRejection = true;
                    await database.SaveChangesAsync(cancellationToken);
                    await CompleteAsync(rejection.Reason);
                    issue = null;
                    break;
                case null:
                    await CompleteAsync(null);
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        // If terminalization still cannot commit at the attempt limit, leave the source pending.
        // Archiving a completed rejection without its verdict would lose evidence.
        catch (Exception exception)
            when (!completingAdvertRejection || message.ReadCt < options.Value.MaximumAttempts)
        {
            // Do not log exception messages: providers may include raw report/metadata values.
            issue = new WorkIssue(new WorkIssue.RetryableFailure(exception.GetType().Name));
        }

        if (issue is WorkIssue.TerminalFailure or WorkIssue.RetryableFailure)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Independent cancellation is retryable only if the savepoint can be restored.
            await transaction.RollbackToSavepointAsync("delivery_work", cancellationToken);
            database.ChangeTracker.Clear();
            switch (issue)
            {
                case WorkIssue.TerminalFailure terminal:
                    await CompleteAsync(terminal.Reason);
                    break;
                case WorkIssue.RetryableFailure retryable
                    when message.ReadCt >= options.Value.MaximumAttempts:
                    await CompleteAsync(retryable.Reason);
                    break;
                case WorkIssue.RetryableFailure retryable:
                    await queue.SetVtAsync(
                        queueName,
                        message.MsgId,
                        options.Value.RetryDelaySeconds,
                        cancellationToken
                    );
                    logger.LogWarning(
                        "Queue {Queue} message {MessageId} retry {Attempt}: {Reason}",
                        queueName,
                        message.MsgId,
                        message.ReadCt,
                        retryable.Reason
                    );
                    break;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken);
        if (quarantinedReason is not null)
        {
            logger.LogWarning(
                "Queue {Queue} message {MessageId} quarantined after {Attempts} attempts: {Reason}",
                queueName,
                message.MsgId,
                message.ReadCt,
                quarantinedReason
            );
        }
        return true;

        async Task CompleteAsync(string? rejectionReason)
        {
            if (rejectionReason is not null)
            {
                await history.AddQuarantineAsync(
                    new QuarantinedReport(
                        queueName,
                        message.MsgId,
                        message.ReadCt,
                        rejectionReason,
                        message.Message ?? "null",
                        DateTimeOffset.UtcNow
                    ),
                    cancellationToken
                );
            }
            await history.ArchiveAsync(queueName, message.MsgId, cancellationToken);
            quarantinedReason = rejectionReason;
        }
    }

    private async Task<WorkIssue?> IngestAsync(
        NpgmqClient queue,
        string envelope,
        CancellationToken cancellationToken
    )
    {
        var input = ReadEnvelope<ReceiveReportInput>(envelope);
        if (
            input is null
            || input.ReceptionId == Guid.Empty
            || input.OriginalReport.IsDefault
            || input.Topic is null
            || !Uri.TryCreate(input.BrokerEndpoint, UriKind.Absolute, out var broker)
            || broker.Scheme is not ("ws" or "wss")
            || !string.IsNullOrEmpty(broker.UserInfo)
        )
        {
            return new WorkIssue(new WorkIssue.TerminalFailure("InvalidQueueEnvelope"));
        }
        var parts = input.Topic.Split('/');
        if (
            parts.Length != 4
            || parts[0] != "meshcore"
            || parts[3] != "packets"
            || string.IsNullOrEmpty(parts[1])
            || parts[1].IndexOfAny(['+', '#', '\0']) >= 0
            || parts[2].Length != 64
            || !parts[2].All(char.IsAsciiHexDigit)
        )
        {
            return new WorkIssue(new WorkIssue.TerminalFailure("InvalidTopic"));
        }
        var stored = await ingestion.IngestReportAsync(
            new(
                input.ReceptionId,
                input.BrokerEndpoint,
                new(
                    input.OriginalReport,
                    new ReportContext("mqtt", parts[1], parts[2], input.ArrivedAt)
                )
            ),
            cancellationToken
        );
        return await stored.Match(
            left: error =>
                Task.FromResult<WorkIssue?>(
                    error switch
                    {
                        IngestReportError.InvalidReport invalid => new WorkIssue(
                            new WorkIssue.TerminalFailure(invalid.Cause.ToString())
                        ),
                        IngestReportError.UnknownRegion => new WorkIssue(
                            new WorkIssue.TerminalFailure(nameof(IngestReportError.UnknownRegion))
                        ),
                        IngestReportError.ConcurrentCreation => new WorkIssue(
                            new WorkIssue.RetryableFailure(
                                nameof(IngestReportError.ConcurrentCreation)
                            )
                        ),
                        null => throw new InvalidOperationException(
                            "Uninitialized ingestion error."
                        ),
                    }
                ),
            right: async result =>
            {
                switch (result)
                {
                    case IngestReportResult.Duplicate duplicate:
                        logger.LogInformation(
                            "Duplicate reception {ReceptionId} from observer {Observer} via broker {Broker} arriving at {ArrivedAt}",
                            duplicate.ReceptionId,
                            parts[2].ToLowerInvariant(),
                            input.BrokerEndpoint,
                            input.ArrivedAt
                        );
                        return null;
                    case IngestReportResult.Captured capture:
                        await capture.Content.Match(
                            none: () => Task.CompletedTask,
                            some: async content =>
                            {
                                var group =
                                    $"{(byte)content.Type}:{content.PayloadVersion}:{Convert.ToHexStringLower(content.PayloadHash.AsSpan())}";
                                await queue.SendAsync(
                                    options.Value.ContentQueue,
                                    new ContentWork(capture.ReceptionId),
                                    new Dictionary<string, object> { ["x-pgmq-group"] = group },
                                    cancellationToken
                                );
                            }
                        );
                        return null;
                    default:
                        throw new InvalidOperationException("Uninitialized ingestion result.");
                }
            }
        );
    }

    private async Task<WorkIssue?> ProcessContentAsync(
        string envelope,
        CancellationToken cancellationToken
    )
    {
        var work = ReadEnvelope<ContentWork>(envelope);
        if (work is null || work.ReceptionId == Guid.Empty)
        {
            return new WorkIssue(new WorkIssue.TerminalFailure("InvalidQueueEnvelope"));
        }
        var reception = await database
            .MeshPacketReceptions.Include(row => row.Packet)
                .ThenInclude(packet => packet!.Content)
            .SingleOrDefaultAsync(row => row.Id == work.ReceptionId, cancellationToken);
        if (reception?.Packet is not { } packet)
        {
            return new WorkIssue(new WorkIssue.TerminalFailure("MissingReceptionPacket"));
        }
        if (
            await database.ReceptionPathAssessments.AnyAsync(
                row => row.ReceptionId == work.ReceptionId,
                cancellationToken
            )
        )
        {
            return null;
        }
        var content = packet.Content;
        var wasPending = content.PayloadFacts is null;
        payloads.Interpret(content, cancellationToken);
        if (content.AdvertRejection is { } reason)
        {
            return new WorkIssue(new WorkIssue.CompletedAdvertRejection(reason));
        }
        if (wasPending)
        {
            await database.SaveChangesAsync(cancellationToken);
        }
        if (content.PayloadVersion != MeshCorePacket.SupportedPayloadVersion)
        {
            // Opaque/future content is preserved; no unsupported domain effect is invented.
            return await AssessPathAsync(work.ReceptionId, cancellationToken);
        }
        var failure = packet.Type switch
        {
            PacketType.GroupText => await ProcessGroupTextAsync(
                work.ReceptionId,
                cancellationToken
            ),
            PacketType.Advert => await ProcessAdvertAsync(work.ReceptionId, cancellationToken),
            _ => null,
        };
        return failure ?? await AssessPathAsync(work.ReceptionId, cancellationToken);
    }

    private async Task<WorkIssue?> AssessPathAsync(
        Guid receptionId,
        CancellationToken cancellationToken
    ) =>
        (await paths.AssessReceptionAsync(new(receptionId), cancellationToken)).Match<WorkIssue?>(
            left: error =>
                error switch
                {
                    IPathAssessmentManager.AssessReceptionError.MissingReceptionPacket =>
                        new WorkIssue(new WorkIssue.TerminalFailure("MissingReceptionPacket")),
                    IPathAssessmentManager.AssessReceptionError.SaveFailed => new WorkIssue(
                        new WorkIssue.RetryableFailure("PathAssessmentSaveFailed")
                    ),
                    null => throw new InvalidOperationException(
                        "Uninitialized path assessment error."
                    ),
                },
            right: _ => null
        );

    private async Task<WorkIssue?> ProcessGroupTextAsync(
        Guid receptionId,
        CancellationToken cancellationToken
    ) =>
        (
            await groupText.ProcessGroupTextAsync(new(receptionId), cancellationToken)
        ).Match<WorkIssue?>(
            left: error =>
                error == ProcessGroupTextError.ConcurrentCreation
                    ? new WorkIssue(new WorkIssue.RetryableFailure(error.ToString()))
                    : new WorkIssue(new WorkIssue.TerminalFailure(error.ToString())),
            right: _ => null
        );

    private async Task<WorkIssue?> ProcessAdvertAsync(
        Guid receptionId,
        CancellationToken cancellationToken
    ) =>
        (await nodes.ProcessStoredAdvertAsync(receptionId, cancellationToken)).Match<WorkIssue?>(
            left: error =>
                error == ProcessAdvertError.ConcurrentNodeCreation
                    ? new WorkIssue(new WorkIssue.RetryableFailure(error.ToString()))
                    : new WorkIssue(new WorkIssue.TerminalFailure(error.ToString())),
            right: _ => null
        );

    private static T? ReadEnvelope<T>(string envelope)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(envelope);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
