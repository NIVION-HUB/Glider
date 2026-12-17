using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Glider.Protocol;
using Xunit;

namespace Glider.Protocol.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public void EventDirections_MatchProtocolV1Schema()
    {
        Assert.True(ProtocolEventTypes.IsBrainToClient(ProtocolEventTypes.AxQuery));
        Assert.False(ProtocolEventTypes.IsClientToBrain(ProtocolEventTypes.AxQuery));

        Assert.True(ProtocolEventTypes.IsClientToBrain(ProtocolEventTypes.AxResult));
        Assert.True(ProtocolEventTypes.IsClientToBrain(ProtocolEventTypes.AxElements));
        Assert.False(ProtocolEventTypes.IsBrainToClient(ProtocolEventTypes.AxResult));

        Assert.Equal(19, ProtocolEventTypes.ClientToBrainEvents.Count);
        Assert.Equal(15, ProtocolEventTypes.BrainToClientEvents.Count);

        Assert.Throws<InvalidOperationException>(() =>
            ProtocolCodec.SerializeClientEvent(ProtocolEventTypes.AxQuery, new AxQuery { QueryId = "ax_1" }));
    }

    [Fact]
    public void BinaryMediaHeader_MatchesBigEndianStructPackBdi()
    {
        // Python: struct.pack(">BdI", 1, 1.5, 42)
        // 1 -> 0x01
        // 1.5 (IEEE-754 float64 BE) -> 3F F8 00 00 00 00 00 00
        // 42 (uint32 BE) -> 00 00 00 2A
        var packed = BinaryMediaHeader.PackFrame(MediaKind.ScreenFrame, 1.5, 42u, [0xFF, 0xD8, 0xFF]);
        Assert.Equal(16, packed.Length);
        byte[] expectedHeader = [0x01, 0x3F, 0xF8, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x2A];
        Assert.Equal(expectedHeader, packed[..13]);
        Assert.Equal([0xFF, 0xD8, 0xFF], packed[13..]);

        Assert.True(BinaryMediaHeader.TryParse(packed, out var parsed));
        Assert.Equal(MediaKind.ScreenFrame, parsed.Kind);
        Assert.Equal(1.5, parsed.TimestampSeconds);
        Assert.Equal(42u, parsed.Sequence);

        var audioPacket = BinaryMediaHeader.PackFrame(MediaKind.AudioIn, 2.25, 7u, [0x01, 0x02, 0x03, 0x04]);
        Assert.True(BinaryMediaHeader.TryParse(audioPacket, out var parsedAudio));
        Assert.Equal(MediaKind.AudioIn, parsedAudio.Kind);
        Assert.Equal(7u, parsedAudio.Sequence);
    }

    [Fact]
    public void OwnerProof_ComputesAndVerifiesExpectedHmacSha256()
    {
        const string token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var nonce = OwnerProof.GenerateNonce(48);
        Assert.InRange(nonce.Length, 32, 128);

        var appProof = OwnerProof.ComputeClientProof(token, nonce);
        var brainProof = OwnerProof.ComputeBrainProof(token, nonce);

        Assert.Equal(64, appProof.Length);
        Assert.Equal(64, brainProof.Length);
        Assert.NotEqual(appProof, brainProof);

        Assert.Equal("GLIDER_OWNER_TOKEN", OwnerProof.TokenEnvVar);
        Assert.Equal("GLIDER_OWNER_BRAIN", OwnerProof.BrainEnvVar);
        Assert.Equal("/v1/glider-probe", OwnerProof.ProbePath);

        Assert.True(OwnerProof.VerifyBrainProof(token, nonce, brainProof));
        Assert.False(OwnerProof.VerifyBrainProof(token, nonce, appProof)); // App proof is NOT accepted as brain proof.
        Assert.False(OwnerProof.VerifyBrainProof(token, nonce, "deadbeef"));
        Assert.False(OwnerProof.VerifyBrainProof(token, nonce, null));
    }

    [Fact]
    public void SessionCreate_SerializesWithoutForbiddenNullOptionalProperties()
    {
        var json = ProtocolCodec.SerializeClientEvent(
            ProtocolEventTypes.SessionCreate,
            new SessionCreate
            {
                Client = "Glider.Windows/0.3",
                Platform = "windows",
                Modes = ["dry-run", "background", "guide"],
                Mode = "dry-run",
                Capture = "app",
                TargetApp = "notepad",
                Capabilities = ["ax.query", "ax.elements"],
                Displays = [new DisplayInfo { Id = 1, WidthPt = 1920, HeightPt = 1080, Scale = 1.0, Origin = [0, 0] }]
            },
            id: "c_1");

        using var doc = JsonDocument.Parse(json);
        var data = doc.RootElement.GetProperty("data");
        Assert.False(data.TryGetProperty("owner_nonce", out _));
        Assert.False(data.TryGetProperty("owner_proof", out _));
        Assert.False(data.TryGetProperty("drive_consent", out _));
        Assert.Equal("windows", data.GetProperty("platform").GetString());
        Assert.Equal("app", data.GetProperty("capture").GetString());
    }

    [Fact]
    public async Task WebSocketSession_AbortsOnInvalidBrainOwnerProof()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var clientSock = await listener.AcceptTcpClientAsync();
            await using var stream = clientSock.GetStream();
            var buf = new byte[4096];
            var n = await stream.ReadAsync(buf);
            var req = Encoding.UTF8.GetString(buf, 0, n);
            var keyLine = req.Split("\r\n").First(l => l.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase));
            var wsKey = keyLine.Split(':')[1].Trim();
            var accept = Convert.ToBase64String(
                System.Security.Cryptography.SHA1.HashData(
                    Encoding.ASCII.GetBytes(wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));

            var handshake = $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake));

            // Consume client's session.create frame header + masked payload, then reply with invalid owner_proof.
            _ = await stream.ReadAsync(buf);

            var badReply = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "session.created",
                id = "b_1",
                session = "s_1",
                ts = 0.0,
                data = new
                {
                    session = "s_1",
                    brain = "glider/0.3",
                    owner_proof = new string('0', 64)
                }
            });
            // Send unmasked server->client text frame (FIN=1, opcode=1)
            var frame = new List<byte> { 0x81 };
            if (badReply.Length < 126) frame.Add((byte)badReply.Length);
            else { frame.Add(126); frame.Add((byte)(badReply.Length >> 8)); frame.Add((byte)(badReply.Length & 0xFF)); }
            frame.AddRange(badReply);
            await stream.WriteAsync(frame.ToArray());
            await Task.Delay(150);
        });

        await using var client = new GliderWebSocketSession();
        var token = OwnerProof.GenerateOwnerTokenHex();
        var nonce = OwnerProof.GenerateNonce();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            client.ConnectAndVerifyAsync(
                new Uri($"ws://127.0.0.1:{port}/v1/session"),
                new SessionCreate { Modes = ["dry-run"], Mode = "dry-run" },
                token,
                nonce,
                CancellationToken.None));

        Assert.False(client.IsVerified);
        Assert.False(client.TryEnqueueScreenFrame(0.1, 1, [0xFF, 0xD8]));
        await serverTask;
    }
}
