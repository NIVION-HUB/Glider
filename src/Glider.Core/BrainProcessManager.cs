using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Glider.Protocol;

namespace Glider.Core;

public enum ListenerKind
{
    Nothing,
    GliderBrain,
    Other
}

/// <summary>
/// Discovers existing listeners via /v1/glider-probe (expecting WebSocket close 1008 PolicyViolation)
/// and spawns/owns the local Glider Python brain with GLIDER_OWNER_TOKEN + GLIDER_OWNER_BRAIN
/// passed strictly in child process environment variables.
/// </summary>
public sealed class BrainProcessManager : IAsyncDisposable
{
    private Process? _ownedProcess;

    public string? OwnerToken { get; private set; }
    public Uri? OwnedBrainUri { get; private set; }
    public bool OwnsProcess => _ownedProcess is { HasExited: false };

    public static async Task<ListenerKind> ProbeListenerAsync(Uri brainUri, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        try
        {
            using var tcp = new TcpClient();
            var host = brainUri.Host;
            var port = brainUri.Port > 0 ? brainUri.Port : 8765;
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            return ListenerKind.Nothing;
        }

        try
        {
            using var ws = new ClientWebSocket();
            if (brainUri.IsLoopback)
            {
                ws.Options.Proxy = null;
            }

            var probeUri = new UriBuilder(brainUri) { Path = OwnerProof.ProbePath }.Uri;
            await ws.ConnectAsync(probeUri, cts.Token).ConfigureAwait(false);
            var buf = new byte[128];
            var res = await ws.ReceiveAsync(buf, cts.Token).ConfigureAwait(false);
            if (res.MessageType == WebSocketMessageType.Close && ws.CloseStatus == WebSocketCloseStatus.PolicyViolation)
            {
                return ListenerKind.GliderBrain;
            }

            return ListenerKind.Other;
        }
        catch
        {
            return ListenerKind.Other;
        }
    }

    public async Task<Uri> EnsureBrainAsync(
        Uri preferredUri,
        string pythonExecutable,
        string brainRoot,
        string? providerSpec,
        IReadOnlyDictionary<string, string>? extraEnv,
        CancellationToken ct)
    {
        // Restart our own previous child brain (if any) so updated provider/STT/key env vars apply.
        StopOwnedBrain();

        var probe = await ProbeListenerAsync(preferredUri, TimeSpan.FromMilliseconds(900), ct).ConfigureAwait(false);
        if (probe == ListenerKind.GliderBrain)
        {
            // Another brain instance is already listening; do not spawn or kill it.
            // Reuse token only if launcher exported it for this exact URL.
            var envToken = Environment.GetEnvironmentVariable(OwnerProof.TokenEnvVar);
            var envBrain = Environment.GetEnvironmentVariable(OwnerProof.BrainEnvVar);
            if (!string.IsNullOrEmpty(envToken) && envToken.Length >= 32 &&
                string.Equals(envBrain, preferredUri.ToString(), StringComparison.Ordinal))
            {
                OwnerToken = envToken;
                OwnedBrainUri = preferredUri;
            }
            return preferredUri;
        }

        var targetUri = preferredUri;
        if (probe == ListenerKind.Other)
        {
            // Preferred port is occupied by another program; bind an ephemeral loopback port.
            var freePort = GetFreeLoopbackPort();
            targetUri = new UriBuilder(preferredUri) { Port = freePort }.Uri;
        }

        StopOwnedBrain();

        var token = OwnerProof.GenerateOwnerTokenHex();
        OwnerToken = token;
        OwnedBrainUri = targetUri;

        var psi = new ProcessStartInfo
        {
            FileName = pythonExecutable,
            WorkingDirectory = brainRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-m");
        psi.ArgumentList.Add("glider.cli");
        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add("--host");
        psi.ArgumentList.Add(targetUri.Host);
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(targetUri.Port.ToString());
        if (!string.IsNullOrWhiteSpace(providerSpec))
        {
            psi.ArgumentList.Add("--app-provider");
            psi.ArgumentList.Add(providerSpec);
        }

        var srcPath = Path.Combine(brainRoot, "src");
        var existingPythonPath = Environment.GetEnvironmentVariable("PYTHONPATH");
        psi.Environment["PYTHONPATH"] = string.IsNullOrEmpty(existingPythonPath)
            ? srcPath
            : $"{srcPath}{Path.PathSeparator}{existingPythonPath}";
        psi.Environment["PYTHONUNBUFFERED"] = "1";
        psi.Environment["GLIDER_EXIT_WITH_APP"] = "1";
        psi.Environment[OwnerProof.TokenEnvVar] = token;
        psi.Environment[OwnerProof.BrainEnvVar] = targetUri.ToString();

        if (extraEnv is not null)
        {
            foreach (var (k, v) in extraEnv)
            {
                psi.Environment[k] = v;
            }
        }

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Glider Python brain.");
        _ownedProcess = proc;

        // Drain stdout/stderr asynchronously so buffers never deadlock.
        _ = Task.Run(async () => { while (await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false) is not null) { } });
        _ = Task.Run(async () => { while (await proc.StandardError.ReadLineAsync().ConfigureAwait(false) is not null) { } });

        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (proc.HasExited)
            {
                throw new InvalidOperationException($"Glider brain exited early with code {proc.ExitCode}.");
            }

            if (await ProbeListenerAsync(targetUri, TimeSpan.FromMilliseconds(400), ct).ConfigureAwait(false) ==
                ListenerKind.GliderBrain)
            {
                return targetUri;
            }

            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        StopOwnedBrain();
        throw new TimeoutException($"Timed out waiting for Glider brain at {targetUri}.");
    }

    public void StopOwnedBrain()
    {
        var proc = _ownedProcess;
        _ownedProcess = null;
        if (proc is null)
        {
            return;
        }

        try
        {
            if (!proc.HasExited)
            {
                try { proc.StandardInput.Close(); } catch { }
                if (!proc.WaitForExit(1000))
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
        }
        catch
        {
        }
        finally
        {
            proc.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        StopOwnedBrain();
        return ValueTask.CompletedTask;
    }

    private static int GetFreeLoopbackPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
