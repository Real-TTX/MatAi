using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Entities;

namespace MatAi.Tests;

/// <summary>
/// The SSH of the tests: no server, it records what it was asked and answers <c>ran: &lt;command&gt;</c> with exit code 0 (a command <c>fail</c> exits 1), a file
/// <c>file: &lt;path&gt;</c>, and shows the host key <see cref="HostKey"/>. The end-to-end check (tests/e2e) runs the real <see cref="SshNetRunner"/> against an sshd.
/// </summary>
public sealed class FakeSsh : ISshRunner
{
    public const string HostKey = "ssh-ed25519 SHA256:fake-host-key";

    public static readonly FakeSsh Instance = new();

    public ConcurrentQueue<(SshTarget Target, string Kind, string Input)> Calls { get; } = new();

    public IReadOnlyList<(SshTarget Target, string Kind, string Input)> To(string host) => Calls.Where(c => c.Target.Host == host).ToList();

    public Task<ToolOutcome> RunAsync(SshTarget target, string command, TimeSpan timeout, int limit, CancellationToken ct)
    {
        Calls.Enqueue((target, "exec", command));
        if (target.PinnedHostKey is { } pinned && pinned != HostKey)
        {
            return Task.FromResult(ToolOutcome.Failed("host key changed"));
        }

        var (text, cut) = ToolOutput.Cap("ran: " + command, limit);
        return Task.FromResult(new ToolOutcome(ToolRunStatus.Done, text, command == "fail" ? 1 : 0, cut, HostKey));
    }

    public Task<ToolOutcome> ReadFileAsync(SshTarget target, string path, TimeSpan timeout, int limit, CancellationToken ct)
    {
        Calls.Enqueue((target, "read", path));
        return Task.FromResult(new ToolOutcome(ToolRunStatus.Done, "file: " + path, null, false, HostKey));
    }
}

/// <summary>An MCP server of the tests: <c>list_apps</c> says it only reads, <c>remove_app</c> that it is destructive, <c>restart_app</c> says nothing.</summary>
public sealed class FakeMcp : IMcpConnector
{
    public static readonly FakeMcp Instance = new();

    public ConcurrentQueue<(string Server, string Token, string Tool, string Arguments, McpPerson? Person)> Calls { get; } = new();

    public Task<IReadOnlyList<McpTool>> ListToolsAsync(UnlockedCredential server, TimeSpan timeout, CancellationToken ct)
    {
        var schema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["name"] = new JsonObject { ["type"] = "string" } } };
        IReadOnlyList<McpTool> tools =
        [
            new("list_apps", "Lists the apps.", (JsonObject)schema.DeepClone(), new McpHints(true, false)),
            new("remove_app", "Removes an app.", (JsonObject)schema.DeepClone(), new McpHints(false, true)),
            new("restart_app", "Restarts an app.", (JsonObject)schema.DeepClone(), new McpHints(null, null)),
        ];
        return Task.FromResult(tools);
    }

    public Task<ToolOutcome> CallAsync(UnlockedCredential server, string tool, JsonObject arguments, McpPerson? person, TimeSpan timeout, int limit, CancellationToken ct)
    {
        Calls.Enqueue((server.Credential.Name, server.Secret ?? string.Empty, tool, arguments.ToJsonString(), person));
        return Task.FromResult(new ToolOutcome(ToolRunStatus.Done, $"{tool} answered"));
    }
}

/// <summary>
/// The mail of the tests: no server, it keeps what it was asked to send (MatSMTP counts as connected). An address that starts with <c>refuse</c> is refused, as
/// a mail server would. The end-to-end check (tests/e2e) sends through the real <see cref="MatAi.Core.Mail.SmtpMailSender"/> to the SMTP sink of its stub.
/// </summary>
public sealed class FakeMail : MatAi.Core.Mail.IMailSender
{
    public static readonly FakeMail Instance = new();

    public ConcurrentQueue<MatAi.Core.Mail.OutgoingMail> Sent { get; } = new();

    public IReadOnlyList<MatAi.Core.Mail.OutgoingMail> To(string address) => Sent.Where(m => m.To.Contains(address)).ToList();

    public bool IsConfigured => true;

    public string? Describe() => "Through MatSMTP (fake:2025) as matai@example.test.";

    public Task SendAsync(MatAi.Core.Mail.OutgoingMail mail, CancellationToken ct = default)
    {
        if (mail.To.Any(a => a.StartsWith("refuse", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("5.7.1 Relaying denied");
        }

        Sent.Enqueue(mail);
        return Task.CompletedTask;
    }
}
