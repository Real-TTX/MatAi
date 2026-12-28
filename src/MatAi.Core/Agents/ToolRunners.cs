using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MatAi.Core.Connectors;
using MatAi.Core.Entities;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace MatAi.Core.Agents;

/// <summary>What a tool returned: how it ended, the exit code of a command, the output (cut at the agent's limit) and the host key a server showed.</summary>
public sealed record ToolOutcome(ToolRunStatus Status, string Output, int? ExitCode = null, bool Truncated = false, string? HostKey = null)
{
    /// <summary>
    /// The files the tool brought into the conversation, made or shows (ids of <see cref="ChatFile"/>, saved through <see cref="ToolContext.Files"/>). They hang on its
    /// result: the person sees them, the model hears their ids, and a model that sees gets the pictures.
    /// </summary>
    public IReadOnlyList<long> Files { get; init; } = [];

    public static ToolOutcome Failed(string message) => new(ToolRunStatus.Failed, message);
}

/// <summary>Where an SSH tool goes and how it signs in (the secret in plain text, only for the time of the call).</summary>
public sealed record SshTarget(string Host, int Port, string Username, string? PrivateKey, string? Passphrase, string? Password, string? PinnedHostKey)
{
    public static SshTarget Of(UnlockedCredential unlocked) => new(
        unlocked.Credential.Host!,
        unlocked.Credential.Port ?? 22,
        unlocked.Credential.Username!,
        unlocked.Credential.Kind == CredentialKind.SshKey ? unlocked.Secret : null,
        unlocked.Passphrase,
        unlocked.Credential.Kind == CredentialKind.SshPassword ? unlocked.Secret : null,
        unlocked.Credential.HostKey);
}

/// <summary>Runs a command or reads a file on a server over SSH (the tests replace it).</summary>
public interface ISshRunner
{
    Task<ToolOutcome> RunAsync(SshTarget target, string command, TimeSpan timeout, int limit, CancellationToken ct);

    Task<ToolOutcome> ReadFileAsync(SshTarget target, string path, TimeSpan timeout, int limit, CancellationToken ct);
}

/// <summary>A tool of an MCP server as the agent is offered it.</summary>
public sealed record McpTool(string Name, string? Description, JsonObject Schema, McpHints Hints);

/// <summary>For whom a tool of a bound app is called (docs/ARCHITECTURE.md "ai.tools", "Who is asking").</summary>
/// <param name="Id">The person's number in this MatAi: the same person always has the same one, and it says nothing about who they are.</param>
/// <param name="Subject">Their subject at MatIdentity; null for an account that is not linked with it.</param>
public sealed record McpPerson(long Id, string? Subject);

/// <summary>Talks to an MCP server (Streamable HTTP) with the credential's bearer token (the tests replace it).</summary>
public interface IMcpConnector
{
    Task<IReadOnlyList<McpTool>> ListToolsAsync(UnlockedCredential server, TimeSpan timeout, CancellationToken ct);

    /// <param name="person">Null: nobody can say for whom, or the server is none of the family's apps.</param>
    Task<ToolOutcome> CallAsync(UnlockedCredential server, string tool, JsonObject arguments, McpPerson? person, TimeSpan timeout, int limit, CancellationToken ct);
}

/// <summary>The output of a tool cut at a limit of characters.</summary>
public static class ToolOutput
{
    public static (string Text, bool Truncated) Cap(string text, int limit)
        => text.Length <= limit ? (text, false) : (text[..limit], true);
}

/// <summary>
/// SSH through SSH.NET: a key or a password, the host key pinned on first use (a server that shows another key is refused), a timeout for the whole call and the
/// output read as it comes and cut at the limit (a command that writes more is stopped). A file is read over SFTP, never through a shell.
/// </summary>
public sealed class SshNetRunner : ISshRunner
{
    public async Task<ToolOutcome> RunAsync(SshTarget target, string command, TimeSpan timeout, int limit, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        string? seen = null;
        try
        {
            using var client = new SshClient(Connection(target, timeout));
            client.HostKeyReceived += (_, e) => seen = Check(target, e);
            await client.ConnectAsync(cts.Token);
            using var cmd = client.CreateCommand(command);
            cmd.CommandTimeout = timeout;
            var output = new CappedText(limit);
            var running = cmd.ExecuteAsync(cts.Token);
            var stdout = PumpAsync(cmd.OutputStream, output, cmd, cts.Token);
            var stderr = PumpAsync(cmd.ExtendedOutputStream, output, cmd, cts.Token);
            try
            {
                await running;
            }
            catch (OperationCanceledException) when (output.Full && !ct.IsCancellationRequested)
            {
                // Stopped because it wrote more than the limit: what was read counts.
            }

            await Task.WhenAll(stdout, stderr);
            client.Disconnect();
            return new ToolOutcome(ToolRunStatus.Done, output.Text, cmd.ExitStatus, output.Full, seen);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ToolOutcome(ToolRunStatus.TimedOut, $"Stopped after {timeout.TotalSeconds:0} s.", HostKey: seen);
        }
        catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException or IOException or InvalidOperationException or TimeoutException)
        {
            return ToolOutcome.Failed(Explain(target, ex));
        }
    }

    public async Task<ToolOutcome> ReadFileAsync(SshTarget target, string path, TimeSpan timeout, int limit, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        string? seen = null;
        try
        {
            using var client = new SftpClient(Connection(target, timeout));
            client.HostKeyReceived += (_, e) => seen = Check(target, e);
            await client.ConnectAsync(cts.Token);
            await using var stream = await client.OpenAsync(path, FileMode.Open, FileAccess.Read, cts.Token);
            var buffer = new byte[Math.Min(limit * 4L + 4, 4 * 1024 * 1024)];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), cts.Token)) > 0)
            {
                read += n;
            }

            var more = read == buffer.Length || stream.Position < stream.Length;
            client.Disconnect();
            var (text, cut) = ToolOutput.Cap(new UTF8Encoding(false, false).GetString(buffer, 0, read), limit);
            return new ToolOutcome(ToolRunStatus.Done, text, null, cut || more, seen);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ToolOutcome(ToolRunStatus.TimedOut, $"Stopped after {timeout.TotalSeconds:0} s.", HostKey: seen);
        }
        catch (SftpPathNotFoundException)
        {
            return ToolOutcome.Failed($"{path} does not exist.");
        }
        catch (SftpPermissionDeniedException)
        {
            return ToolOutcome.Failed($"{target.Username} may not read {path}.");
        }
        catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException or IOException or InvalidOperationException or TimeoutException)
        {
            return ToolOutcome.Failed(Explain(target, ex));
        }
    }

    /// <summary>The host key in the form MatAi pins (<c>ssh-ed25519 SHA256:…</c>); a different pinned one refuses the connection.</summary>
    private static string Check(SshTarget target, HostKeyEventArgs e)
    {
        var seen = $"{e.HostKeyName} SHA256:{e.FingerPrintSHA256}";
        e.CanTrust = target.PinnedHostKey is null || string.Equals(target.PinnedHostKey, seen, StringComparison.Ordinal);
        return seen;
    }

    private static ConnectionInfo Connection(SshTarget target, TimeSpan timeout)
    {
        AuthenticationMethod method = target.PrivateKey is { } key
            ? new PrivateKeyAuthenticationMethod(target.Username, SshKeys.Open(key, target.Passphrase))
            : new PasswordAuthenticationMethod(target.Username, target.Password ?? string.Empty);
        return new ConnectionInfo(target.Host, target.Port, target.Username, method) { Timeout = timeout < TimeSpan.FromSeconds(15) ? timeout : TimeSpan.FromSeconds(15) };
    }

    private static async Task PumpAsync(Stream stream, CappedText output, SshCommand command, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var decoder = new UTF8Encoding(false, false).GetDecoder();
        var chars = new char[8192 + 4];
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buffer, ct)) > 0)
            {
                var count = decoder.GetChars(buffer, 0, n, chars, 0);
                if (!output.Append(chars.AsSpan(0, count)))
                {
                    command.CancelAsync();
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
            // The command ended or was stopped.
        }
    }

    private static string Explain(SshTarget target, Exception ex) => ex switch
    {
        SshConnectionException when target.PinnedHostKey is not null && ex.Message.Contains("Key exchange", StringComparison.OrdinalIgnoreCase)
            => $"The host key of {target.Host} is not the one MatAi pinned ({target.PinnedHostKey}). If the server was set up again, forget the host key on the credential.",
        SshAuthenticationException => $"{target.Host} did not accept the sign-in of {target.Username}.",
        System.Net.Sockets.SocketException => $"{target.Host}:{target.Port} cannot be reached ({ex.Message}).",
        SshOperationTimeoutException or TimeoutException => $"{target.Host}:{target.Port} did not answer in time.",
        _ => $"SSH to {target.Host} failed: {ex.Message}",
    };

    /// <summary>The output of both streams, up to a limit; thread-safe (stdout and stderr are read at once).</summary>
    private sealed class CappedText(int limit)
    {
        private readonly StringBuilder _text = new();

        public bool Full { get; private set; }

        public string Text
        {
            get
            {
                lock (_text)
                {
                    return _text.ToString();
                }
            }
        }

        /// <summary>Adds what came; false once the limit is reached (the rest is not kept).</summary>
        public bool Append(ReadOnlySpan<char> part)
        {
            lock (_text)
            {
                var room = limit - _text.Length;
                if (part.Length > room)
                {
                    _text.Append(part[..Math.Max(0, room)]);
                    Full = true;
                    return false;
                }

                _text.Append(part);
                return true;
            }
        }
    }
}

/// <summary>An HTTP request with an API token: the token goes in its header, never anywhere else; the answer is the status line and the body (cut at the limit).</summary>
public sealed class HttpToolRunner
{
    public const string ClientName = "matai-tools";

    private readonly IHttpClientFactory _http;

    public HttpToolRunner(IHttpClientFactory http)
    {
        _http = http;
    }

    public async Task<ToolOutcome> SendAsync(UnlockedCredential api, string method, Uri url, string? body, string? contentType, TimeSpan timeout, int limit, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        var header = api.Credential.HeaderName ?? "Authorization";
        var value = string.IsNullOrEmpty(api.Credential.Scheme) ? api.Secret ?? string.Empty : api.Credential.Scheme + " " + api.Secret;
        request.Headers.TryAddWithoutValidation(header, value);
        request.Headers.Accept.ParseAdd("application/json, text/plain, */*");
        if (body is not null && method is not ("GET" or "HEAD"))
        {
            request.Content = new StringContent(body, Encoding.UTF8);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.TryParse(contentType ?? "application/json", out var type) ? type : new MediaTypeHeaderValue("application/json");
        }

        try
        {
            using var response = await _http.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            var buffer = new char[limit + 1];
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await reader.ReadAsync(buffer.AsMemory(read), cts.Token)) > 0)
            {
                read += n;
            }

            var text = new string(buffer, 0, Math.Min(read, limit));
            var status = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
            return new ToolOutcome(ToolRunStatus.Done, status + "\n\n" + text, (int)response.StatusCode, read > limit);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ToolOutcome(ToolRunStatus.TimedOut, $"No answer within {timeout.TotalSeconds:0} s.");
        }
        catch (HttpRequestException ex)
        {
            return ToolOutcome.Failed($"{url.Host} cannot be reached ({ex.Message}).");
        }
    }
}

/// <summary>
/// An MCP server over Streamable HTTP with the official C# SDK: the tools it offers (with what it says of them: read-only, destructive) and a call of one. The
/// bearer token of the credential goes in <c>Authorization</c>. A connection per call keeps nothing open (MatOS's endpoint is stateless).
/// </summary>
public sealed class McpConnector : IMcpConnector
{
    /// <summary>The number of the person in this MatAi.</summary>
    public const string PersonHeader = "X-Mat-Person";

    /// <summary>The subject of the person at MatIdentity, only when their account is linked with it.</summary>
    public const string SubjectHeader = "X-Mat-Person-Subject";

    private readonly IHttpClientFactory _http;

    public McpConnector(IHttpClientFactory http)
    {
        _http = http;
    }

    public async Task<IReadOnlyList<McpTool>> ListToolsAsync(UnlockedCredential server, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        await using var client = await ConnectAsync(server, null, timeout, cts.Token);
        var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
        return tools.Select(t => new McpTool(
            t.Name,
            t.Description,
            JsonNode.Parse(t.JsonSchema.GetRawText()) as JsonObject ?? new JsonObject { ["type"] = "object" },
            new McpHints(t.ProtocolTool.Annotations?.ReadOnlyHint, t.ProtocolTool.Annotations?.DestructiveHint))).ToList();
    }

    public async Task<ToolOutcome> CallAsync(UnlockedCredential server, string tool, JsonObject arguments, McpPerson? person, TimeSpan timeout, int limit, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await using var client = await ConnectAsync(server, person, timeout, cts.Token);
            var args = arguments.ToDictionary(p => p.Key, p => (object?)(p.Value is null ? null : JsonSerializer.Deserialize<JsonElement>(p.Value.ToJsonString())));
            var result = await client.CallToolAsync(tool, args, cancellationToken: cts.Token);
            var text = new StringBuilder();
            foreach (var block in result.Content)
            {
                text.Append(block is TextContentBlock t ? t.Text : $"[{block.Type}]").Append('\n');
            }

            if (text.Length == 0 && result.StructuredContent is { } structured)
            {
                text.Append(structured.GetRawText());
            }

            var (output, cut) = ToolOutput.Cap(text.ToString().TrimEnd(), limit);
            return new ToolOutcome(result.IsError == true ? ToolRunStatus.Failed : ToolRunStatus.Done, output, null, cut);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ToolOutcome(ToolRunStatus.TimedOut, $"No answer within {timeout.TotalSeconds:0} s.");
        }
        catch (Exception ex) when (ex is HttpRequestException or McpException or IOException or JsonException or InvalidOperationException)
        {
            return ToolOutcome.Failed($"The MCP server {server.Credential.Name} failed: {ex.Message}");
        }
    }

    private async Task<McpClient> ConnectAsync(UnlockedCredential server, McpPerson? person, TimeSpan timeout, CancellationToken ct)
    {
        var options = new HttpClientTransportOptions
        {
            Endpoint = new Uri(server.Credential.BaseUrl!),
            TransportMode = HttpTransportMode.StreamableHttp,
            ConnectionTimeout = timeout,
            Name = "matai-" + server.Credential.Name,
        };
        var headers = new Dictionary<string, string>();
        if (!string.IsNullOrEmpty(server.Secret))
        {
            headers["Authorization"] = "Bearer " + server.Secret;
        }

        if (person is not null)
        {
            headers[PersonHeader] = person.Id.ToString(CultureInfo.InvariantCulture);
            if (person.Subject is { Length: > 0 and <= 200 } subject && subject.All(c => c is > ' ' and <= '~'))
            {
                headers[SubjectHeader] = subject;
            }
        }

        if (headers.Count > 0)
        {
            options.AdditionalHeaders = headers;
        }

        var transport = new HttpClientTransport(options, _http.CreateClient(HttpToolRunner.ClientName), ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, new McpClientOptions { ClientInfo = new Implementation { Name = "MatAi", Version = AppVersion.Current } }, cancellationToken: ct);
    }
}
