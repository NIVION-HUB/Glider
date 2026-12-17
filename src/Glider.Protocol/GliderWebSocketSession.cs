using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace Glider.Protocol;

/// <summary>
/// Single-connection Protocol v1 WebSocket transport:
/// - one serialized outbound send loop (bounded frame channel drops stale screens, never control/safety replies)
/// - one receive loop
/// - constant-time owner HMAC verification before allowing frames or commands
/// </summary>
public sealed class GliderWebSocketSession : IAsyncDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly Channel<string> _controlQueue = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Channel<byte[]> _audioQueue = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false });
    private readonly Channel<(byte[] FramePacket, string MetaJson)> _frameQueue = Channel.CreateBounded<(byte[], string)>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false });

    private CancellationTokenSource? _cts;
    private Task? _sendLoop;
    private Task? _receiveLoop;
    private long _nextId;
    private int _verified;

    public bool IsVerified => Volatile.Read(ref _verified) == 1;
    public WebSocketState State => _ws.State;

    public event Func<Envelope, Task>? EnvelopeReceived;
    public event Action<Exception?>? Disconnected;

    public async Task<SessionCreated> ConnectAndVerifyAsync(
        Uri endpoint,
        SessionCreate createPayload,
        string? ownerToken,
        string? ownerNonce,
        CancellationToken ct)
    {
        if (endpoint.Scheme != "ws" && endpoint.Scheme != "wss")
        {
            throw new ArgumentException($"Unsupported WebSocket scheme '{endpoint.Scheme}'.", nameof(endpoint));
        }

        // Bypass system HTTP proxy for loopback addresses so localhost brain never fails with HTTP 400.
        if (endpoint.IsLoopback)
        {
            _ws.Options.Proxy = null;
        }

        await _ws.ConnectAsync(endpoint, ct).ConfigureAwait(false);

        var finalCreate = createPayload;
        if (!string.IsNullOrEmpty(ownerToken) && !string.IsNullOrEmpty(ownerNonce))
        {
            finalCreate = createPayload with
            {
                OwnerNonce = ownerNonce,
                OwnerProof = OwnerProof.ComputeClientProof(ownerToken, ownerNonce)
            };
        }

        var createJson = ProtocolCodec.SerializeClientEvent(
            ProtocolEventTypes.SessionCreate,
            finalCreate,
            id: NextEventId());
        var bytes = Encoding.UTF8.GetBytes(createJson);
        await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);

        var firstText = await ReceiveSingleTextMessageAsync(ct).ConfigureAwait(false);
        var env = ProtocolCodec.ParseBrainEnvelope(firstText);
        if (env.Type != ProtocolEventTypes.SessionCreated)
        {
            throw new InvalidOperationException($"Expected '{ProtocolEventTypes.SessionCreated}', got '{env.Type}'.");
        }

        var created = ProtocolCodec.DeserializeData<SessionCreated>(env);
        if (!string.IsNullOrEmpty(ownerToken) && !string.IsNullOrEmpty(ownerNonce))
        {
            if (!OwnerProof.VerifyBrainProof(ownerToken, ownerNonce, created.OwnerProof))
            {
                await _ws.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "Brain not verified", CancellationToken.None)
                    .ConfigureAwait(false);
                throw new UnauthorizedAccessException("Brain not verified");
            }
        }

        Volatile.Write(ref _verified, 1);
        _cts = new CancellationTokenSource();
        _sendLoop = Task.Run(() => RunSendLoopAsync(_cts.Token), CancellationToken.None);
        _receiveLoop = Task.Run(() => RunReceiveLoopAsync(_cts.Token), CancellationToken.None);

        if (EnvelopeReceived is not null)
        {
            await EnvelopeReceived.Invoke(env).ConfigureAwait(false);
        }

        return created;
    }

    public ValueTask SendControlAsync<TPayload>(string eventType, TPayload payload, double? ts = null)
    {
        if (!IsVerified && eventType != ProtocolEventTypes.SessionCreate)
        {
            throw new InvalidOperationException("Brain not verified yet; refusing outbound control message.");
        }

        var json = ProtocolCodec.SerializeClientEvent(eventType, payload, id: NextEventId(), ts: ts);
        return _controlQueue.Writer.WriteAsync(json);
    }

    public bool TryEnqueueScreenFrame(double timestampSeconds, uint sequence, ReadOnlySpan<byte> jpegBytes, FrameMeta? meta = null)
    {
        if (!IsVerified)
        {
            return false;
        }

        var packet = BinaryMediaHeader.PackFrame(MediaKind.ScreenFrame, timestampSeconds, sequence, jpegBytes);
        var metaJson = meta is null
            ? ""
            : ProtocolCodec.SerializeClientEvent(ProtocolEventTypes.MediaFrameMeta, meta, id: NextEventId(), ts: timestampSeconds);
        return _frameQueue.Writer.TryWrite((packet, metaJson));
    }

    public bool TryEnqueueAudioChunk(double timestampSeconds, uint sequence, ReadOnlySpan<byte> pcm16Bytes)
    {
        if (!IsVerified || pcm16Bytes.IsEmpty)
        {
            return false;
        }

        var packet = BinaryMediaHeader.PackFrame(MediaKind.AudioIn, timestampSeconds, sequence, pcm16Bytes);
        return _audioQueue.Writer.TryWrite(packet);
    }

    private async Task RunSendLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                while (_controlQueue.Reader.TryRead(out var json))
                {
                    await SendTextAsync(json, ct).ConfigureAwait(false);
                }

                while (_audioQueue.Reader.TryRead(out var audioPacket))
                {
                    await _ws.SendAsync(audioPacket, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                }

                if (_frameQueue.Reader.TryRead(out var item))
                {
                    await _ws.SendAsync(item.FramePacket, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(item.MetaJson))
                    {
                        await SendTextAsync(item.MetaJson, ct).ConfigureAwait(false);
                    }
                    continue;
                }

                var ctrlWait = _controlQueue.Reader.WaitToReadAsync(ct).AsTask();
                var audioWait = _audioQueue.Reader.WaitToReadAsync(ct).AsTask();
                var frameWait = _frameQueue.Reader.WaitToReadAsync(ct).AsTask();
                await Task.WhenAny(ctrlWait, audioWait, frameWait).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Disconnected?.Invoke(ex);
        }
    }

    private async Task RunReceiveLoopAsync(CancellationToken ct)
    {
        Exception? failure = null;
        try
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                var (messageType, payload) = await ReceiveFullMessageAsync(ct).ConfigureAwait(false);
                if (messageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (messageType == WebSocketMessageType.Text)
                {
                    var json = Encoding.UTF8.GetString(payload);
                    var env = ProtocolCodec.ParseBrainEnvelope(json);
                    if (EnvelopeReceived is not null)
                    {
                        await EnvelopeReceived.Invoke(env).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            Disconnected?.Invoke(failure);
        }
    }

    private async Task SendTextAsync(string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }

    private async Task<string> ReceiveSingleTextMessageAsync(CancellationToken ct)
    {
        var (kind, data) = await ReceiveFullMessageAsync(ct).ConfigureAwait(false);
        if (kind != WebSocketMessageType.Text)
        {
            throw new InvalidOperationException($"Expected text frame, received {kind}.");
        }
        return Encoding.UTF8.GetString(data);
    }

    private async Task<(WebSocketMessageType Type, byte[] Payload)> ReceiveFullMessageAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return (WebSocketMessageType.Close, []);
            }

            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return (result.MessageType, ms.ToArray());
            }
        }
    }

    private string NextEventId() => $"c_{Interlocked.Increment(ref _nextId)}";

    public async ValueTask DisposeAsync()
    {
        _controlQueue.Writer.TryComplete();
        _frameQueue.Writer.TryComplete();
        _cts?.Cancel();
        if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (_sendLoop is not null)
        {
            await Task.WhenAny(_sendLoop, Task.Delay(500)).ConfigureAwait(false);
        }
        if (_receiveLoop is not null)
        {
            await Task.WhenAny(_receiveLoop, Task.Delay(500)).ConfigureAwait(false);
        }

        _cts?.Dispose();
        _ws.Dispose();
    }
}
