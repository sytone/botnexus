using System.Net;
using System.Net.Sockets;
using System.Text;

namespace BotNexus.Integration.Cli.Tests;

/// <summary>
/// Loopback stand-in for the two github.com OAuth device-flow endpoints the CLI calls during
/// <c>provider setup --provider github-copilot</c>. The packaged CLI runs out of process, so a
/// handler cannot be injected; the CLI is pointed here through
/// <c>BOTNEXUS_COPILOT_OAUTH_BASE_URL</c> instead. A raw <see cref="TcpListener"/> is used because
/// it needs no URL ACL on Windows and no ASP.NET Core reference in this test project.
/// </summary>
internal sealed class FakeGitHubOAuthServer : IAsyncDisposable
{
    public const string UserCode = "ABCD-1234";
    public const string VerificationUri = "https://github.com/login/device";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;
    private int _deviceCodeRequests;

    public FakeGitHubOAuthServer()
    {
        _listener.Start();
        BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _acceptLoop = AcceptLoopAsync(_stop.Token);
    }

    /// <summary>Value for <c>BOTNEXUS_COPILOT_OAUTH_BASE_URL</c>.</summary>
    public string BaseUrl { get; }

    /// <summary>Number of device-code requests served; proves the CLI used the fake.</summary>
    public int DeviceCodeRequests => Volatile.Read(ref _deviceCodeRequests);

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try
        {
            await _acceptLoop;
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
        _stop.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(ct);
            _ = ServeAsync(client, ct);
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var (path, body) = await ReadRequestAsync(stream, ct);
            string json;
            if (path == "/login/device/code" && body.Contains("client_id=", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _deviceCodeRequests);
                json = $$"""{"device_code":"fake-device-code","user_code":"{{UserCode}}","verification_uri":"{{VerificationUri}}","interval":1,"expires_in":900}""";
            }
            else if (path == "/login/oauth/access_token")
            {
                json = """{"error":"authorization_pending"}""";
            }
            else
            {
                await WriteResponseAsync(stream, "404 Not Found", """{"error":"not_found"}""", ct);
                return;
            }

            await WriteResponseAsync(stream, "200 OK", json, ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            // The CLI is killed as soon as the prompt appears, so a poll can be cut off mid-exchange.
        }
    }

    private static async Task<(string Path, string Body)> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new List<byte>();
        var chunk = new byte[4096];
        int headerEnd;
        while ((headerEnd = IndexOfHeaderEnd(buffer)) < 0)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0)
                throw new IOException("Connection closed before request headers completed.");
            buffer.AddRange(chunk.AsSpan(0, read).ToArray());
        }

        var headers = Encoding.ASCII.GetString(buffer.GetRange(0, headerEnd).ToArray());
        var lines = headers.Split("\r\n");
        var path = lines[0].Split(' ')[1];
        var contentLength = lines
            .Skip(1)
            .Select(line => line.Split(':', 2))
            .Where(parts => parts.Length == 2 && parts[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            .Select(parts => int.Parse(parts[1].Trim(), System.Globalization.CultureInfo.InvariantCulture))
            .FirstOrDefault();

        var bodyStart = headerEnd + 4;
        while (buffer.Count - bodyStart < contentLength)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0)
                throw new IOException("Connection closed before request body completed.");
            buffer.AddRange(chunk.AsSpan(0, read).ToArray());
        }

        return (path, Encoding.UTF8.GetString(buffer.GetRange(bodyStart, contentLength).ToArray()));
    }

    private static int IndexOfHeaderEnd(List<byte> buffer)
    {
        for (var i = 0; i + 3 < buffer.Count; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, string status, string json, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }
}
