using System;
using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Pogo.WindowsClient;

internal static class DeviceChannel
{
    internal static string Version(IControlledDesktop desktop) => desktop.ConnectedAccess
        ? (desktop.SelfTest ? "pogo-win-test/20" : "pogo-win/20")
        : (desktop.SelfTest ? "pogo-win-test/8" : "pogo-win/8");

    internal static async Task Connect(ClientWebSocket socket, Uri endpoint, HttpMessageInvoker handler,
        string subprotocol, CancellationToken token)
    {
        // Management, control and preview must all use the one protocol the
        // operator approved. Reconnection never offers a second choice.
        socket.Options.AddSubProtocol(Wire.CheckedSubprotocol(subprotocol));
        // A rejected handshake (revocation, incompatible gateway, wrong
        // address) must not result in a background authentication loop.
        socket.Options.CollectHttpResponseDetails = true;
        try { await socket.ConnectAsync(endpoint, handler, token); }
        catch (WebSocketException e) when (e.WebSocketErrorCode == WebSocketError.UnsupportedProtocol ||
            (int)socket.HttpStatusCode is >= 300 and < 500 and not 408 and not 429)
        {
            throw new AuthenticationException("设备连接未通过网关校验。", e);
        }
        if (socket.SubProtocol != subprotocol) throw Wire.Invalid();
    }

    internal static async Task<JsonElement> Receive(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.GetMemory(1), token);
            if (part.MessageType == WebSocketMessageType.Close)
            {
                if (socket.CloseStatus == WebSocketCloseStatus.PolicyViolation)
                    throw new AuthenticationException("设备授权已失效。");
                throw new EndOfStreamException();
            }
            if (part.MessageType != WebSocketMessageType.Text || part.Count + buffer.WrittenCount > Wire.MaxBytes)
                throw Wire.Invalid();
            buffer.Advance(part.Count);
            if (part.EndOfMessage) return Wire.Parse(buffer.WrittenMemory);
        }
    }
}
