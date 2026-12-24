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
using Pulsas.PacketProcessing.Core.Ingestion;
using Pulsas.PacketProcessing.Core.Interpretation;
using Pulsas.Persistence;
using static Pulsas.PacketProcessing.Contracts.Chat.IGroupTextManager;
using static Pulsas.PacketProcessing.Contracts.Ingestion.IObserverStatusManager;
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
    IPacketPayloadManager payloads,
    IObserverStatusManager statuses
) : IReportQueueProcessor
{
    private union WorkIssue(
        WorkIssue.Suppressed,
        IngestReportResult.Captured,
        WorkIssue.ConcurrentWrite,
        WorkIssue.RetryableFailure,
        WorkIssue.TerminalFailure,
        WorkIssue.CompletedAdvertRejection,
        WorkIssue.CompletedReception
    )
    {
        public record ConcurrentWrite;

        public record Suppressed;

        public record RetryableFailure(string Reason);

        public record TerminalFailure(string Reason);

        public record CompletedAdvertRejection(Guid ReceptionId, string Reason);

        public record CompletedReception(
            Guid ReceptionId,
            Guid? NodeId,
            AddedPublicMessage? Message
        );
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
        // Deletion also visits queue rows. Always take the identity gate before a claim.
        await IdentityGate.AcquireAsync(database, false, cancellationToken);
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
        var issue = await ProcessWorkAsync();
        // Reread the winner once, without spending another claim on the conflict.
        if (issue is WorkIssue.ConcurrentWrite)
        {
            await RollbackWorkAsync();
            issue = await ProcessWorkAsync();
        }
        string? retryReason = null;
        string? rejectionReason = null;
        switch (issue)
        {
            case WorkIssue.ConcurrentWrite:
                // Disposing the transaction also rolls back the claim. The consumer backs off.
                return false;
            case WorkIssue.CompletedAdvertRejection rejection:
                await database.SaveChangesAsync(cancellationToken);
                rejectionReason = rejection.Reason;
                break;
            case WorkIssue.TerminalFailure terminal:
                await RollbackWorkAsync();
                rejectionReason = terminal.Reason;
                break;
            case WorkIssue.RetryableFailure retryable:
                await RollbackWorkAsync();
                if (message.ReadCt >= options.Value.MaximumAttempts)
                {
                    rejectionReason = retryable.Reason;
                }
                else
                {
                    retryReason = retryable.Reason;
                }
                break;
        }

        // Finalization failures escape: the claim and all writes roll back, and redelivery recomputes.
        if (retryReason is not null)
        {
            await queue.SetVtAsync(
                queueName,
                message.MsgId,
                options.Value.RetryDelaySeconds,
                cancellationToken
            );
        }
        else
        {
            if (issue is IngestReportResult.Captured capture)
            {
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
            }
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
            if (issue is WorkIssue.Suppressed)
            {
                if (!await queue.DeleteAsync(queueName, message.MsgId, cancellationToken))
                {
                    throw new InvalidOperationException("Could not dismiss blocked delivery.");
                }
            }
            else
            {
                await history.ArchiveAsync(queueName, message.MsgId, cancellationToken);
            }
        }

        switch (issue)
        {
            case IngestReportResult.Captured capture:
                if (capture.NewObserverId is { } newObserverId)
                {
                    await LiveNotifications.PublishObserverAsync(
                        database,
                        newObserverId,
                        created: true,
                        cancellationToken
                    );
                }
                if (
                    capture.PacketNeedingAlias is { } packetId
                    && !await PacketAliasDelivery.TryIssueAsync(
                        database,
                        packetId,
                        cancellationToken
                    )
                )
                {
                    logger.LogWarning(
                        "Packet {PacketId} was captured without a display alias",
                        packetId
                    );
                }
                await capture.Content.Match(
                    none: () => PublishReceptionAsync(capture.ReceptionId, cancellationToken),
                    some: _ => Task.CompletedTask
                );
                await capture.PublicMessage.Match(
                    none: () => Task.CompletedTask,
                    some: linked =>
                        PublishChatUpsertAsync(
                            capture.ReceptionId,
                            linked.ChannelId,
                            linked.MessageId,
                            cancellationToken
                        )
                );
                break;
            case WorkIssue.CompletedAdvertRejection rejection:
                await PublishReceptionAsync(rejection.ReceptionId, cancellationToken);
                break;
            case WorkIssue.CompletedReception completed:
                await PublishReceptionAsync(completed.ReceptionId, cancellationToken);
                if (completed.NodeId is { } nodeId)
                {
                    await LiveNotifications.PublishAsync(
                        database,
                        completed.ReceptionId,
                        LiveNotifications.NodeChanged,
                        nodeId.ToString("D"),
                        cancellationToken
                    );
                }
                if (completed.Message is { } added)
                {
                    await LiveNotifications.PublishAsync(
                        database,
                        completed.ReceptionId,
                        LiveNotifications.ChannelMessageAdded,
                        $"{added.ChannelId:D}:{added.MessageId:D}",
                        cancellationToken
                    );
                    await PublishChatUpsertAsync(
                        completed.ReceptionId,
                        added.ChannelId,
                        added.MessageId,
                        cancellationToken
                    );
                }
                break;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken);
        if (rejectionReason is not null)
        {
            logger.LogWarning(
                "Queue {Queue} message {MessageId} quarantined after {Attempts} attempts: {Reason}",
                queueName,
                message.MsgId,
                message.ReadCt,
                rejectionReason
            );
        }
        if (retryReason is not null)
        {
            logger.LogWarning(
                "Queue {Queue} message {MessageId} retry {Attempt}: {Reason}",
                queueName,
                message.MsgId,
                message.ReadCt,
                retryReason
            );
        }
        return true;

        async Task<WorkIssue?> ProcessWorkAsync()
        {
            try
            {
                return queueName == options.Value.IngestionQueue
                    ? await IngestAsync(message.Message!, cancellationToken)
                    : await ProcessContentAsync(message.Message!, cancellationToken);
            }
            catch (Exception exception)
                when (!cancellationToken.IsCancellationRequested && IsWriteContention(exception))
            {
                return new WorkIssue(new WorkIssue.ConcurrentWrite());
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Provider messages may include raw report/metadata values.
                return new WorkIssue(new WorkIssue.RetryableFailure(exception.GetType().Name));
            }
        }

        async Task RollbackWorkAsync()
        {
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.RollbackToSavepointAsync("delivery_work", cancellationToken);
            database.ChangeTracker.Clear();
        }
    }

    private Task PublishReceptionAsync(Guid id, CancellationToken cancellationToken) =>
        LiveNotifications.PublishAsync(
            database,
            id,
            LiveNotifications.ReceptionProcessed,
            id.ToString("D"),
            cancellationToken
        );

    private Task PublishChatUpsertAsync(
        Guid receptionId,
        Guid channelId,
        Guid messageId,
        CancellationToken cancellationToken
    ) =>
        LiveNotifications.PublishAsync(
            database,
            receptionId,
            LiveNotifications.ChannelMessageUpserted,
            $"{channelId:D}:{messageId:D}",
            cancellationToken
        );

    private async Task<WorkIssue?> IngestAsync(string envelope, CancellationToken cancellationToken)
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
            || parts[3] is not ("packets" or "status")
            || string.IsNullOrEmpty(parts[1])
            || parts[1].IndexOfAny(['+', '#', '\0']) >= 0
            || parts[2].Length != 64
            || !parts[2].All(char.IsAsciiHexDigit)
        )
        {
            return new WorkIssue(new WorkIssue.TerminalFailure("InvalidTopic"));
        }
        var context = new ReportContext("mqtt", parts[1], parts[2], input.ArrivedAt);
        if (parts[3] == "status")
        {
            var status = await statuses.RecordStatusAsync(
                new(input.OriginalReport, context),
                cancellationToken
            );
            return await status.Match<Task<WorkIssue?>>(
                left: error =>
                    Task.FromResult<WorkIssue?>(
                        error == StatusError.ConcurrentWrite
                            ? new WorkIssue(new WorkIssue.ConcurrentWrite())
                            : new WorkIssue(new WorkIssue.TerminalFailure(error.ToString()))
                    ),
                right: async result =>
                {
                    if (result is StatusResult.Suppressed)
                    {
                        return new WorkIssue(new WorkIssue.Suppressed());
                    }
                    if (result is StatusResult.Changed changed)
                    {
                        await LiveNotifications.PublishObserverAsync(
                            database,
                            changed.ObserverId,
                            changed.Created,
                            cancellationToken
                        );
                    }
                    return null;
                }
            );
        }
        var stored = await ingestion.IngestReportAsync(
            new(input.ReceptionId, input.BrokerEndpoint, new(input.OriginalReport, context)),
            cancellationToken
        );
        return stored.Match<WorkIssue?>(
            left: error =>
                error switch
                {
                    IngestReportError.InvalidReport invalid => new WorkIssue(
                        new WorkIssue.TerminalFailure(invalid.Cause.ToString())
                    ),
                    IngestReportError.UnknownRegion => new WorkIssue(
                        new WorkIssue.TerminalFailure(nameof(IngestReportError.UnknownRegion))
                    ),
                    IngestReportError.ConcurrentCreation => new WorkIssue(
                        new WorkIssue.ConcurrentWrite()
                    ),
                    null => throw new InvalidOperationException("Uninitialized ingestion error."),
                },
            right: result =>
            {
                switch (result)
                {
                    case IngestReportResult.Suppressed:
                        return new WorkIssue(new WorkIssue.Suppressed());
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
                        return new WorkIssue(capture);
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
            .MeshPacketReceptions.Include(row => row.Observer)
            .Include(row => row.Packet)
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
        if (
            reception.Suppressed
            || await database.IdentityPolicies.AnyAsync(
                p => p.Blocked && p.PublicKey == reception.Observer.PublicKey,
                cancellationToken
            )
            || await BlockedReports.SignedAsync(
                database,
                content.Type,
                content.PayloadVersion,
                content.Payload,
                cancellationToken
            )
        )
        {
            reception.Suppressed = true;
            await database.SaveChangesAsync(cancellationToken);
            return new WorkIssue(new WorkIssue.Suppressed());
        }
        AddedPublicMessage? addedMessage = null;
        if (
            packet.Type == PacketType.GroupText
            && content.PayloadVersion == MeshCorePacket.SupportedPayloadVersion
        )
        {
            // First association must acquire the content lock before interpretation can write this row.
            var failure = (
                await groupText.ProcessGroupTextAsync(new(work.ReceptionId), cancellationToken)
            ).Match<WorkIssue?>(
                left: error => new WorkIssue(new WorkIssue.TerminalFailure(error.ToString())),
                right: message =>
                {
                    message.Switch(none: () => { }, some: value => addedMessage = value);
                    return null;
                }
            );
            if (failure is not null)
            {
                return failure;
            }
        }
        var wasPending = content.PayloadFacts is null;
        payloads.Interpret(content, cancellationToken);
        if (content.AdvertRejection is { } reason)
        {
            reception.AdvertRejectionProcessed = true;
            return new WorkIssue(new WorkIssue.CompletedAdvertRejection(work.ReceptionId, reason));
        }
        if (wasPending)
        {
            await database.SaveChangesAsync(cancellationToken);
        }
        Guid? changedNode = null;
        if (content.PayloadVersion == MeshCorePacket.SupportedPayloadVersion)
        {
            WorkIssue? failure = null;
            switch (packet.Type)
            {
                case PacketType.Advert:
                    (
                        await nodes.ProcessStoredAdvertAsync(work.ReceptionId, cancellationToken)
                    ).Switch(
                        left: error =>
                            failure = error
                                is ProcessAdvertError.ConcurrentNodeCreation
                                    or ProcessAdvertError.ConcurrentMeasurement
                                ? new WorkIssue(new WorkIssue.ConcurrentWrite())
                                : new WorkIssue(new WorkIssue.TerminalFailure(error.ToString())),
                        right: node =>
                            node.Switch(none: () => { }, some: value => changedNode = value)
                    );
                    break;
            }
            if (failure is not null)
            {
                return failure;
            }
        }
        return await AssessPathAsync(work.ReceptionId, cancellationToken)
            ?? new WorkIssue(
                new WorkIssue.CompletedReception(work.ReceptionId, changedNode, addedMessage)
            );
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
                    IPathAssessmentManager.AssessReceptionError.SaveFailed failure
                        when IsWriteContention(failure.Cause) || IsPathInsertRace(failure.Cause) =>
                        new WorkIssue(new WorkIssue.ConcurrentWrite()),
                    IPathAssessmentManager.AssessReceptionError.SaveFailed => new WorkIssue(
                        new WorkIssue.RetryableFailure("PathAssessmentSaveFailed")
                    ),
                    null => throw new InvalidOperationException(
                        "Uninitialized path assessment error."
                    ),
                },
            right: _ => null
        );

    private static bool IsWriteContention(Exception exception) =>
        exception is DbUpdateConcurrencyException
        || (exception is DbUpdateException update && PostgresWriteErrors.PacketRetired(update))
        || (
            exception as PostgresException ?? exception.InnerException as PostgresException
        )?.SqlState == PostgresErrorCodes.DeadlockDetected;

    private static bool IsPathInsertRace(Exception exception) =>
        exception is DbUpdateException update
        && PostgresWriteErrors.PublicUniqueViolation(update)
            is
                ("path_steps", "IX_path_steps_ContentId_ParentStepId_Width_Prefix")
                or
                ("path_segments", "IX_path_segments_PacketId_Position")
                or
                ("reception_path_assessments", "PK_reception_path_assessments")
                or
                ("neighbour_observations", "IX_neighbour_observations_SourcePacketId_ObserverId");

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
