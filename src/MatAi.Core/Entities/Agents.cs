namespace MatAi.Core.Entities;

/// <summary>What a stored credential is, and so which tool can use it.</summary>
public enum CredentialKind
{
    /// <summary>An SSH key pair (made in MatAi as ed25519, or imported): <c>ssh_exec</c> and <c>ssh_read_file</c> on its host.</summary>
    SshKey = 0,

    /// <summary>An SSH password, for a host that takes no key: the same tools.</summary>
    SshPassword = 1,

    /// <summary>An API token for one base address: <c>http_request</c> under that address, the token in a header.</summary>
    ApiToken = 2,

    /// <summary>An MCP server (Streamable HTTP) with an optional bearer token: its tools.</summary>
    McpServer = 3,

    /// <summary>A mailbox (IMAP to read, SMTP to send; Gmail, Outlook.com, iCloud, GMX … or any server): the mail tools, and a new mail can start an automation.</summary>
    Mailbox = 4,

    /// <summary>A WhatsApp Business number (Meta's Cloud API): sending a message, and a message to the number can start an automation.</summary>
    WhatsApp = 5,

    /// <summary>Access to the web: reading a page as text, and searching through a SearXNG of one's own. No secret.</summary>
    Web = 6,

    /// <summary>A headless Chrome (its DevTools address): opening, reading and using pages like a person, also those that need JavaScript.</summary>
    Browser = 7,
}

/// <summary>
/// A credential of the vault: what an agent may use to reach a server or an API without ever seeing the secret. The secret (a private key, a password, a token)
/// is encrypted with the app's Data Protection keys and never shown again after it was saved; the public key of an SSH key can be. An agent may use a credential
/// only when it is granted to it (<see cref="AgentCredential"/>); every use is a <see cref="ToolRun"/>.
/// </summary>
public class Credential : AuditableEntity
{
    /// <summary>The name the agent and the people see (<c>web-1</c>, <c>github</c>): small letters, digits, <c>-</c> and <c>_</c>, unique.</summary>
    public string Name { get; set; } = string.Empty;

    public CredentialKind Kind { get; set; }

    /// <summary>SSH: the host name or address.</summary>
    public string? Host { get; set; }

    /// <summary>SSH: the port (22 when empty).</summary>
    public int? Port { get; set; }

    /// <summary>SSH: the user on the host.</summary>
    public string? Username { get; set; }

    /// <summary>API token and MCP server: the address everything goes to (a request never leaves it).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>API token: the header that carries it (<c>Authorization</c> by default).</summary>
    public string? HeaderName { get; set; }

    /// <summary>API token: what comes before the token in the header (<c>Bearer</c> by default; empty for a header such as <c>X-Api-Key</c>).</summary>
    public string? Scheme { get; set; }

    /// <summary>SSH key: the public key in OpenSSH's one-line form (for <c>authorized_keys</c>).</summary>
    public string? PublicKey { get; set; }

    /// <summary>SSH key: the SHA-256 fingerprint of the public key.</summary>
    public string? Fingerprint { get; set; }

    /// <summary>The secret, encrypted: the private key (OpenSSH or PEM), the password, the token.</summary>
    public string? SecretProtected { get; set; }

    /// <summary>SSH key: the passphrase of an imported key, encrypted.</summary>
    public string? PassphraseProtected { get; set; }

    /// <summary>SSH: the host key MatAi met first (<c>ssh-ed25519 SHA256:…</c>); a host that shows another one is refused until it is forgotten.</summary>
    public string? HostKey { get; set; }

    public string? Note { get; set; }

    public DateTime? LastUsedUtc { get; set; }

    public int UseCount { get; set; }

    /// <summary>
    /// MCP server: the consumer of an <c>ai.tools</c> binding that made it (<c>matos</c>), or null for one entered by a person. A bound credential's name, address and
    /// token are the binding's and stay fixed; it goes when the binding is removed.
    /// </summary>
    public string? BoundTo { get; set; }

    /// <summary>Who made the binding (<c>matos</c>, <c>manual</c>), with <see cref="BoundTo"/>.</summary>
    public string? ManagedBy { get; set; }

    /// <summary>
    /// A connector (mailbox, WhatsApp, web, browser): its settings that are no secret, as JSON by the keys of its fields (<c>IConnector.Fields</c>). The secrets are
    /// in <see cref="SecretProtected"/> and <see cref="Secret2Protected"/>, never here.
    /// </summary>
    public string? Settings { get; set; }

    /// <summary>A connector's second secret, encrypted (WhatsApp: the app secret that signs its webhook).</summary>
    public string? Secret2Protected { get; set; }

    public bool IsSsh => Kind is CredentialKind.SshKey or CredentialKind.SshPassword;

    /// <summary>A connector: its fields and tools come from its <c>IConnector</c>, not from the columns of SSH, API tokens and MCP servers.</summary>
    public bool IsConnector => Kind >= CredentialKind.Mailbox;
}

/// <summary>
/// An agent: a name, a virtual model, its instructions and the credentials it may use. It talks in the chat; its tools run in MatAi (SSH, HTTP, MCP), a tool that
/// changes something waits for a person to approve it unless the agent's list of allowed commands says it may run.
/// </summary>
public class Agent : AuditableEntity
{
    /// <summary>The name in the chat and in the tags of its requests (<c>agent:ops</c>): small letters, digits, <c>-</c>, unique.</summary>
    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>The virtual model it thinks with (it must be a chat model).</summary>
    public string VirtualModel { get; set; } = "default";

    /// <summary>Its instructions: the system message after the global, the model's ones.</summary>
    public string? Instructions { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Who may talk to it in the chat (administrators by default: its tools reach servers).</summary>
    public ChatAccess Access { get; set; } = ChatAccess.Admins;

    /// <summary>Commands that run without asking: one per line, <c>*</c> matches anything (<c>docker ps*</c>, <c>systemctl status *</c>).</summary>
    public string? AllowedCommands { get; set; }

    /// <summary>Every tool call waits for approval, also a read and an allowed command.</summary>
    public bool AskAlways { get; set; }

    /// <summary>Files: it reads what is attached to the conversation and makes text files (the built-in file tools).</summary>
    public bool Files { get; set; } = true;

    /// <summary>The most model calls of one turn (each may ask for tools).</summary>
    public int MaxSteps { get; set; } = 8;

    /// <summary>The longest a tool may run, in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>The most characters of a tool's output that are kept and given to the model.</summary>
    public int OutputLimit { get; set; } = 16_000;

    public List<AgentCredential> Credentials { get; set; } = [];

    /// <summary>The patterns of <see cref="AllowedCommands"/>.</summary>
    public IReadOnlyList<string> AllowedList
        => (AllowedCommands ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>A grant: the agent may use the credential. Without one the credential does not exist for the agent (least privilege). Really deleted.</summary>
public class AgentCredential : AuditableEntity
{
    public long AgentId { get; set; }

    public Agent? Agent { get; set; }

    public long CredentialId { get; set; }

    public Credential? Credential { get; set; }
}

/// <summary>What a person decided about a tool call, or that the rules let it run.</summary>
public enum ToolRunStatus
{
    /// <summary>Waits for a person to approve or deny it.</summary>
    Waiting = 0,

    /// <summary>It ran and finished (its exit code may still say it failed).</summary>
    Done = 1,

    /// <summary>It could not run or broke off (no connection, refused, an error of the tool).</summary>
    Failed = 2,

    /// <summary>A person said no.</summary>
    Denied = 3,

    /// <summary>The rules refuse it (a credential that is not granted, an address outside the base address); it never asks.</summary>
    Refused = 4,

    /// <summary>It ran longer than the agent's timeout and was stopped.</summary>
    TimedOut = 5,

    /// <summary>A newer question of the person ended the turn before anyone decided.</summary>
    Dropped = 6,

    /// <summary>It runs now (the rules let it, or a person approved it).</summary>
    Running = 7,
}

/// <summary>
/// One tool call of an agent: the log of what ran, where, for whom and with what result, and the state of an approval. Kept a year (Maintenance), never edited
/// afterwards; deleting a conversation, an agent or a credential leaves it.
/// </summary>
public class ToolRun : AuditableEntity
{
    public long AgentId { get; set; }

    public string AgentName { get; set; } = string.Empty;

    /// <summary>The person of the conversation (who asked, and who may approve).</summary>
    public long UserId { get; set; }

    public string Username { get; set; } = string.Empty;

    public long? ConversationId { get; set; }

    /// <summary>The id of the model's tool call (it is answered with this id).</summary>
    public string ToolCallId { get; set; } = string.Empty;

    /// <summary>The tool (<c>ssh_exec</c>, <c>ssh_read_file</c>, <c>http_request</c>, <c>mcp</c>, or a connector's such as <c>mail_send</c>, <c>browser_open</c>).</summary>
    public string Tool { get; set; } = string.Empty;

    /// <summary>The name of the tool for the model (an MCP tool's own name is in <see cref="Input"/>).</summary>
    public string FunctionName { get; set; } = string.Empty;

    public long? CredentialId { get; set; }

    public string? CredentialName { get; set; }

    /// <summary>Where it ran: <c>user@host:port</c>, the address of a request, the MCP server.</summary>
    public string? Target { get; set; }

    /// <summary>What ran: the command, the path, the method and path, the tool and its arguments.</summary>
    public string Input { get; set; } = string.Empty;

    /// <summary>The arguments of the model's tool call as it sent them (JSON).</summary>
    public string Arguments { get; set; } = "{}";

    public ToolRunStatus Status { get; set; }

    /// <summary>Why it had to wait, or why it was refused.</summary>
    public string? Reason { get; set; }

    /// <summary>It ran without asking (the rules allowed it).</summary>
    public bool Automatic { get; set; }

    public long? DecidedByUserId { get; set; }

    public DateTime? DecidedUtc { get; set; }

    public int? ExitCode { get; set; }

    /// <summary>What it returned, cut at the agent's limit.</summary>
    public string? Output { get; set; }

    public bool Truncated { get; set; }

    /// <summary>The files it brought, made or showed: the ids of <see cref="ChatFile"/>, separated by commas.</summary>
    public string? FileIds { get; set; }

    public int DurationMs { get; set; }

    /// <summary>The ids of <see cref="FileIds"/>.</summary>
    public IReadOnlyList<long> FileList
        => string.IsNullOrEmpty(FileIds) ? [] : FileIds.Split(',').Select(id => long.TryParse(id, out var n) ? n : 0).Where(n => n > 0).ToList();
}
