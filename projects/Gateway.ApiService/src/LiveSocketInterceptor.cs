using System.Runtime.CompilerServices;
using HotChocolate.AspNetCore;
using HotChocolate.AspNetCore.Subscriptions;
using HotChocolate.Execution;

namespace Pulsas.Gateway.ApiService;

internal class LiveSocketInterceptor : DefaultSocketSessionInterceptor
{
    private const int MaximumOperations = 3;
    private readonly ConditionalWeakTable<ISocketSession, SocketOperations> operations = new();

    private class SocketOperations
    {
        public SocketSlot[] Slots { get; } =
            Enumerable.Range(0, MaximumOperations).Select(_ => new SocketSlot()).ToArray();
        public bool Closing { get; set; }
    }

    private class SocketSlot
    {
        public Operation? Active { get; set; }
        public Operation? Pending { get; set; }
    }

    private class Operation(IOperationSession operation, CancellationToken cancellationToken)
    {
        private readonly TaskCompletionSource completed = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public string Id => operation.Id;
        public bool IsCompleted => completed.Task.IsCompleted || operation.IsCompleted;
        public bool IsCancelling => cancellationToken.IsCancellationRequested;

        public void TrackCompletion() => operation.Completed += (_, _) => completed.TrySetResult();

        public async Task WaitForCompletionAsync(CancellationToken cancellationToken)
        {
            if (IsCompleted)
            {
                return;
            }
            try
            {
                await completed.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
            }
            catch (TimeoutException) when (IsCompleted)
            {
                // HC marks the session complete before invoking its completion handlers.
                return;
            }
        }
    }

    public override async ValueTask OnRequestAsync(
        ISocketSession session,
        string operationSessionId,
        OperationRequestBuilder requestBuilder,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Capture the native generation before awaiting: HC can register a replacement with
        // the same wire ID before the previous generation finishes its completion callback.
        var operation = session.Operations.SingleOrDefault(operation =>
            operation.Id == operationSessionId
        );
        cancellationToken.ThrowIfCancellationRequested();
        if (operation is null)
        {
            throw new InvalidOperationException("The socket operation is no longer registered.");
        }
        await base.OnRequestAsync(session, operationSessionId, requestBuilder, cancellationToken);
        requestBuilder.SetFlags(RequestFlags.AllowSubscription);
        var state = operations.GetOrCreateValue(session);
        var incoming = new Operation(operation, cancellationToken);
        SocketSlot? reservation;
        Operation? sameId;
        Operation? draining;
        lock (state)
        {
            ThrowIfClosing(state, cancellationToken);
            foreach (var slot in state.Slots)
            {
                if (slot.Pending is { IsCancelling: true })
                {
                    slot.Pending = null;
                }
                if (slot.Active is { IsCompleted: true })
                {
                    slot.Active = null;
                }
            }
            var previous = state.Slots.FirstOrDefault(slot =>
                slot.Active?.Id == operationSessionId
            );
            sameId = previous?.Active;
            reservation = sameId is { IsCancelling: false } ? null : ReserveSlot(state, previous);
            draining = reservation?.Active;
            if (reservation is null)
            {
                state.Closing = true;
            }
            else
            {
                reservation.Pending = incoming;
            }
        }
        if (reservation is not null)
        {
            try
            {
                // Cancellation alone is not completion: keep the slot until HC has unwound
                // the operation's reads, sends, and stream disposal.
                if (sameId is not null && draining is not null && sameId != draining)
                {
                    await Task.WhenAll(
                        sameId.WaitForCompletionAsync(cancellationToken),
                        draining.WaitForCompletionAsync(cancellationToken)
                    );
                }
                else if ((sameId ?? draining) is { } previous)
                {
                    await previous.WaitForCompletionAsync(cancellationToken);
                }
                lock (state)
                {
                    ThrowIfClosing(state, cancellationToken);
                    if (reservation.Pending != incoming)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }
                    incoming.TrackCompletion();
                    reservation.Active = incoming;
                    reservation.Pending = null;
                }
            }
            finally
            {
                lock (state)
                {
                    if (reservation.Pending == incoming)
                    {
                        reservation.Pending = null;
                    }
                }
            }
            return;
        }
        // Native HC registers before interception and reports failures via the socket.
        // Abort instead of queueing rejection frames behind an unresponsive reader.
        var context = session.Connection.HttpContext;
        context.Features.Get<BoundedWebSocketFeature>()?.Abort();
        context.Abort();
        throw new OperationCanceledException("The socket operation limit was exceeded.");
    }

    private static SocketSlot? ReserveSlot(SocketOperations state, SocketSlot? previous) =>
        previous is { Pending: null }
            ? previous
            : state.Slots.FirstOrDefault(slot => slot.Pending is null && slot.Active is null)
                ?? state.Slots.FirstOrDefault(slot =>
                    slot.Pending is null && slot.Active is { IsCancelling: true }
                );

    private static void ThrowIfClosing(SocketOperations state, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (state.Closing)
        {
            throw new OperationCanceledException("The socket is closing.");
        }
    }

    public override ValueTask OnCloseAsync(
        ISocketSession session,
        CancellationToken cancellationToken
    )
    {
        var state = operations.GetOrCreateValue(session);
        lock (state)
        {
            state.Closing = true;
        }
        return base.OnCloseAsync(session, cancellationToken);
    }
}
