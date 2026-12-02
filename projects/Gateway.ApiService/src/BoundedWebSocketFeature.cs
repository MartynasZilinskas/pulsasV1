using System.Net.WebSockets;
using Microsoft.AspNetCore.Http.Features;

namespace Pulsas.Gateway.ApiService;

// Hot Chocolate bounds inbound messages, but the native transport does not time out sends.
internal class BoundedWebSocketFeature(IHttpWebSocketFeature feature) : IHttpWebSocketFeature
{
    private WebSocket? accepted;

    public bool IsWebSocketRequest => feature.IsWebSocketRequest;

    public async Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
    {
        accepted = await feature.AcceptAsync(context);
        return new SendBoundedSocket(accepted);
    }

    public void Abort() => accepted?.Abort();

    private class SendBoundedSocket(WebSocket socket) : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => socket.CloseStatus;
        public override string? CloseStatusDescription => socket.CloseStatusDescription;
        public override WebSocketState State => socket.State;
        public override string? SubProtocol => socket.SubProtocol;

        public override void Abort() => socket.Abort();

        public override void Dispose() => socket.Dispose();

        public override Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer,
            CancellationToken cancellationToken
        ) => socket.ReceiveAsync(buffer, cancellationToken);

        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken
        ) => socket.ReceiveAsync(buffer, cancellationToken);

        public override Task SendAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken
        ) => SendAsync(buffer.AsMemory(), messageType, endOfMessage, cancellationToken).AsTask();

        public override async ValueTask SendAsync(
            ReadOnlyMemory<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Once a protocol frame starts sending, cancelling its operation must not
            // abort sibling operations. The transport deadline alone bounds the write.
            using var timeout = SendDeadline();
            using var abort = timeout.Token.Register(socket.Abort);
            await socket.SendAsync(buffer, messageType, endOfMessage, timeout.Token);
        }

        public override async Task CloseAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken
        )
        {
            using var timeout = SendDeadline();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(
                timeout.Token,
                cancellationToken
            );
            using var abort = timeout.Token.Register(socket.Abort);
            await socket.CloseAsync(closeStatus, statusDescription, cancel.Token);
        }

        public override async Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken
        )
        {
            using var timeout = SendDeadline();
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(
                timeout.Token,
                cancellationToken
            );
            using var abort = timeout.Token.Register(socket.Abort);
            await socket.CloseOutputAsync(closeStatus, statusDescription, cancel.Token);
        }

        private static CancellationTokenSource SendDeadline() => new(TimeSpan.FromSeconds(3));
    }
}
