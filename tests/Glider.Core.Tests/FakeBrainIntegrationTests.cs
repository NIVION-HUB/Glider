using System.Diagnostics;
using System.Text.Json;
using Glider.Protocol;
using Xunit;

namespace Glider.Core.Tests;

public sealed class FakeBrainIntegrationTests
{
    [Fact]
    public async Task LocalGliderFakeBrain_CompletesTwoWayHmacHandshakeAndDryRunSession()
    {
        var appRoot = FindAppRoot();
        var brainRoot = Path.Combine(appRoot, "brain");
        var script = Path.Combine(brainRoot, "scripts", "fake_brain.py");
        var python = Path.Combine(appRoot, ".venv", "Scripts", "python.exe");
        Assert.True(File.Exists(script), $"Missing fake_brain.py at {script}");
        Assert.True(File.Exists(python), $"Missing Python venv at {python}");

        var ownerToken = OwnerProof.GenerateOwnerTokenHex();
        var tmpData = Path.Combine(Path.GetTempPath(), $"glider-fakebrain-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpData);

        var psi = new ProcessStartInfo
        {
            FileName = python,
            WorkingDirectory = brainRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("--provider");
        psi.ArgumentList.Add("fake:demo");
        psi.ArgumentList.Add("--data-dir");
        psi.ArgumentList.Add(tmpData);
        psi.Environment["PYTHONPATH"] = Path.Combine(brainRoot, "src");
        psi.Environment["PYTHONUNBUFFERED"] = "1";
        psi.Environment[OwnerProof.TokenEnvVar] = ownerToken;

        using var proc = Process.Start(psi)!;
        try
        {
            var portLine = await proc.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(portLine);
            Assert.StartsWith("PORT ", portLine!);
            var port = int.Parse(portLine![5..].Trim());
            var uri = new Uri($"ws://127.0.0.1:{port}/v1/session");

            await VerifyDryRunRoundTripAsync(uri, ownerToken, expectedBrainPrefix: "glider/", expectedProvider: "fake:demo");
        }
        finally
        {
            try { proc.StandardInput.Close(); } catch { }
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { Directory.Delete(tmpData, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task BrainProcessManager_SpawnsLocalGliderCliServeAndVerifiesOwnerHandshake()
    {
        var appRoot = FindAppRoot();
        var brainRoot = Path.Combine(appRoot, "brain");
        var python = Path.Combine(appRoot, ".venv", "Scripts", "python.exe");
        var tmpRoot = Path.Combine(Path.GetTempPath(), $"glider-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpRoot);

        // Pick a free ephemeral port so we never collide with a running Glider brain on 8765.
        int port;
        using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        }

        await using var mgr = new BrainProcessManager();
        try
        {
            var preferredUri = new Uri($"ws://127.0.0.1:{port}/v1/session");
            var extraEnv = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["GLIDER_DATA_DIR"] = Path.Combine(tmpRoot, "data"),
                ["GLIDER_RUNS_DIR"] = Path.Combine(tmpRoot, "runs"),
                ["GLIDER_DECIDER"] = "fake"
            };

            var uri = await mgr.EnsureBrainAsync(preferredUri, python, brainRoot, "fake:demo", extraEnv, CancellationToken.None);
            Assert.True(mgr.OwnsProcess);
            Assert.False(string.IsNullOrEmpty(mgr.OwnerToken));

            await VerifyDryRunRoundTripAsync(uri, mgr.OwnerToken!, expectedBrainPrefix: "glider/", expectedProvider: "fake:demo");
        }
        finally
        {
            mgr.StopOwnedBrain();
            try { Directory.Delete(tmpRoot, recursive: true); } catch { }
        }
    }

    private static async Task VerifyDryRunRoundTripAsync(Uri uri, string ownerToken, string expectedBrainPrefix, string expectedProvider)
    {
        Assert.Equal(ListenerKind.GliderBrain, await BrainProcessManager.ProbeListenerAsync(uri, TimeSpan.FromSeconds(3), CancellationToken.None));

        await using var ws = new GliderWebSocketSession();
        var receivedTypes = new List<string>();
        var errors = new List<string>();
        var tcsDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        ws.EnvelopeReceived += env =>
        {
            lock (receivedTypes) receivedTypes.Add(env.Type);
            if (env.Type == ProtocolEventTypes.Error)
            {
                var err = ProtocolCodec.DeserializeData<ErrorEvent>(env);
                lock (errors) errors.Add($"{err.Code}: {err.Message}");
            }
            else if (env.Type == ProtocolEventTypes.TaskUpdated)
            {
                var t = ProtocolCodec.DeserializeData<TaskUpdated>(env);
                if (t.State == "done") tcsDone.TrySetResult(true);
            }
            else if (env.Type == ProtocolEventTypes.ComputerCommands)
            {
                var cmds = ProtocolCodec.DeserializeData<CommandsEvent>(env);
                var results = cmds.Cmds.Select(c => new CommandResult
                {
                    CmdId = c.CmdId,
                    Ok = true,
                    At = 0.2,
                    Observed = new Dictionary<string, object?> { ["via"] = "dry-run", ["planned"] = Array.Empty<string>() }
                }).ToList();
                return ws.SendControlAsync(ProtocolEventTypes.ComputerCommandResults, new CommandResults { Results = results }, 0.2).AsTask();
            }
            return Task.CompletedTask;
        };

        var nonce = OwnerProof.GenerateNonce();
        var created = await ws.ConnectAndVerifyAsync(
            uri,
            new SessionCreate
            {
                Client = "Glider.Tests/0.3",
                Platform = "windows",
                Modes = ["dry-run", "background", "guide"],
                Mode = "dry-run",
                Capture = "screen",
                Capabilities = ["ax.query", "ax.elements"],
                Displays = [new DisplayInfo { Id = 1, WidthPt = 1920, HeightPt = 1080, Scale = 1.0, Origin = [0, 0] }]
            },
            ownerToken,
            nonce,
            CancellationToken.None);

        Assert.True(ws.IsVerified);
        Assert.StartsWith(expectedBrainPrefix, created.Brain, StringComparison.Ordinal);
        Assert.Equal(expectedProvider, created.Provider);
        Assert.True(OwnerProof.VerifyBrainProof(ownerToken, nonce, created.OwnerProof));

        // Send a sanitized multiline frames_held first, then clear with a real JPEG frame and ask fake:demo.
        var sanitizedReason = SessionCoordinator.SanitizeFramesHeldReason("Access is denied.\r\n\r\nPlease check.");
        await ws.SendControlAsync(
            ProtocolEventTypes.ClientState,
            new ClientState
            {
                Held = [],
                Pointer = new Point2D { X = 0, Y = 0 },
                DriveConsent = false,
                FramesHeld = sanitizedReason,
                FramesHeldSince = 0.01
            },
            0.02);

        await ws.SendControlAsync(
            ProtocolEventTypes.ClientState,
            new ClientState
            {
                Held = [],
                Pointer = new Point2D { X = 0, Y = 0 },
                DriveConsent = false,
                FramesHeld = null,
                FramesHeldSince = null
            },
            0.03);

        byte[] validJpeg = Convert.FromBase64String(
            "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAABAAEDASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAb/xAAUEAEAAAAAAAAAAAAAAAAAAAAA/8QAFQEBAQAAAAAAAAAAAAAAAAAAAAX/xAAUEQEAAAAAAAAAAAAAAAAAAAAA/9oADAMBAAIRAxEAPwCdABmX/9k=");
        Assert.True(ws.TryEnqueueScreenFrame(
            0.05,
            1,
            validJpeg,
            new FrameMeta { Seq = 1, Width = 1, Height = 1, Display = 1, Scale = 1.0, ChangedRect = [], Captured = 0.05 }));

        await Task.Delay(150);
        await ws.SendControlAsync(ProtocolEventTypes.InputTextAppend, new InputTextAppend { Text = "show me a dry run" }, 0.06);

        var done = await Task.WhenAny(tcsDone.Task, Task.Delay(TimeSpan.FromSeconds(12)));
        Assert.True(done == tcsDone.Task, $"Timed out waiting for fake:demo task done. Received: [{string.Join(", ", receivedTypes)}], Errors: [{string.Join(" | ", errors)}]");
        Assert.Empty(errors);
        Assert.Contains(ProtocolEventTypes.SessionCreated, receivedTypes);
        Assert.Contains(ProtocolEventTypes.ComputerCommands, receivedTypes);
    }

    private static string FindAppRoot()
    {
        var cur = new DirectoryInfo(AppContext.BaseDirectory);
        while (cur is not null)
        {
            if (File.Exists(Path.Combine(cur.FullName, "Glider.sln")) &&
                File.Exists(Path.Combine(cur.FullName, "brain", "scripts", "fake_brain.py")))
            {
                return cur.FullName;
            }
            cur = cur.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate standalone Glider root containing Glider.sln and brain/scripts/fake_brain.py.");
    }
}
