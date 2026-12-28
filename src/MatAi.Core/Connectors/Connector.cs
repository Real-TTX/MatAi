using System.Text.Json;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Entities;
using MatAi.Core.Files;

namespace MatAi.Core.Connectors;

/// <summary>What a field of a connector's form takes.</summary>
public enum ConnectorFieldType
{
    Text = 0,
    Number = 1,
    Url = 2,
    Email = 3,

    /// <summary>A secret: encrypted into the credential (<see cref="ConnectorField.SecretSlot"/>), never in the settings, never shown again.</summary>
    Secret = 4,

    Select = 5,
    Check = 6,

    /// <summary>Several lines (a list).</summary>
    Lines = 7,
}

public sealed record ConnectorOption(string Value, string Label);

/// <summary>
/// A field of a connector's form. The page draws it from this description (no page per connector): its label, its hint, a select's options, and when it shows
/// (<see cref="ShowIf"/> another field has one of <see cref="ShowValues"/>).
/// </summary>
public sealed record ConnectorField(string Key, string Label, ConnectorFieldType Type = ConnectorFieldType.Text)
{
    public string? Hint { get; init; }

    public bool Required { get; init; }

    public string? Default { get; init; }

    public IReadOnlyList<ConnectorOption> Options { get; init; } = [];

    /// <summary>The key of the field this one depends on.</summary>
    public string? ShowIf { get; init; }

    /// <summary>The values of <see cref="ShowIf"/> that show this field, separated by commas.</summary>
    public string? ShowValues { get; init; }

    public string? Placeholder { get; init; }

    public int MaxLength { get; init; } = 500;

    /// <summary>Shown in a fixed-width font (addresses, hosts, numbers).</summary>
    public bool Mono { get; init; }

    /// <summary>A secret: 1 is <see cref="Credential.SecretProtected"/>, 2 is <see cref="Credential.Secret2Protected"/>.</summary>
    public int SecretSlot { get; init; }
}

/// <summary>The settings of a connector as a person entered them (by the keys of its fields): read with defaults, written as JSON without secrets.</summary>
public sealed class ConnectorSettings
{
    private readonly Dictionary<string, string> _values;

    public ConnectorSettings(IEnumerable<KeyValuePair<string, string?>>? values = null)
    {
        _values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in values ?? [])
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                _values[key] = value.Trim();
            }
        }
    }

    public IReadOnlyDictionary<string, string> Values => _values;

    public string? this[string key]
    {
        get => _values.TryGetValue(key, out var v) ? v : null;
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                _values.Remove(key);
            }
            else
            {
                _values[key] = value.Trim();
            }
        }
    }

    public string Get(string key, string fallback) => this[key] ?? fallback;

    public int? Int(string key) => int.TryParse(this[key], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;

    public bool Bool(string key) => this[key] is "true" or "on" or "1";

    /// <summary>The lines of a list field (also separated by commas), trimmed, without empty ones.</summary>
    public IReadOnlyList<string> Lines(string key)
        => (this[key] ?? string.Empty).Split(['\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The settings of a credential (its JSON); empty for one without.</summary>
    public static ConnectorSettings Of(Credential credential)
    {
        if (string.IsNullOrWhiteSpace(credential.Settings))
        {
            return new ConnectorSettings();
        }

        try
        {
            return new ConnectorSettings(JsonSerializer.Deserialize<Dictionary<string, string?>>(credential.Settings));
        }
        catch (JsonException)
        {
            return new ConnectorSettings();
        }
    }

    /// <summary>The JSON of the fields that are no secret (in the order of the fields).</summary>
    public string ToJson(IEnumerable<ConnectorField> fields)
    {
        var json = new JsonObject();
        foreach (var field in fields.Where(f => f.Type != ConnectorFieldType.Secret))
        {
            if (this[field.Key] is { } value)
            {
                json[field.Key] = value;
            }
        }

        return json.ToJsonString();
    }
}

/// <summary>Which secrets a form brings and which the credential already has.</summary>
public sealed record SecretState(bool Creating, bool HasSecret, bool HasSecret2, bool StoredSecret, bool StoredSecret2)
{
    public bool Secret => HasSecret || StoredSecret;

    public bool Secret2 => HasSecret2 || StoredSecret2;
}

/// <summary>What the rules say about one call of a connector's tool, what the log shows of it (<see cref="Input"/>) and where it goes.</summary>
public sealed record ConnectorPlan(ToolDecision Decision, string Input, string? Target = null);

/// <summary>Where a tool runs: for which agent and conversation (a browser keeps its page per conversation), with which timeout and output limit.</summary>
public sealed record ToolContext(long AgentId, long? ConversationId, TimeSpan Timeout, int Limit)
{
    /// <summary>The files of the conversation: bring one in, send one out.</summary>
    public IToolFiles Files { get; init; } = NoToolFiles.Instance;

    /// <summary>The agent's model reads pictures: one named in <see cref="ToolOutcome.Files"/> is shown to it after the result.</summary>
    public bool Vision { get; init; }
}

/// <summary>The result of the Test button: whether the connector answered, and what to tell the person.</summary>
public sealed record ConnectorTest(bool Ok, string Message);

/// <summary>
/// A connector: a kind of the vault with its own fields, tools and test (mail, WhatsApp, web, browser). MatAi's code knows connectors only through this contract:
/// the page draws <see cref="Fields"/>, the vault keeps the settings and the secrets, the agent runner offers the tools of the granted ones and runs them, the
/// rules (<see cref="ToolRules.Connector"/>) decide what waits for a person.
/// </summary>
public interface IConnector
{
    CredentialKind Kind { get; }

    /// <summary>The name of the kind on the pages: "Mailbox".</summary>
    string Label { get; }

    /// <summary>One line for the select of kinds: what it is for.</summary>
    string Summary { get; }

    IReadOnlyList<ConnectorField> Fields { get; }

    /// <summary>The function names of its tools (unique among all connectors).</summary>
    IReadOnlyList<string> Tools { get; }

    /// <summary>
    /// Checks the settings and the secrets of a form and completes them (a preset fills its hosts); the errors by field key. <paramref name="current"/> is the
    /// credential as it is (null for a new one).
    /// </summary>
    void Validate(ConnectorSettings settings, SecretState secrets, Credential? current, List<(string Field, string Message)> errors);

    /// <summary>Where it reaches, for the lists and the log: <c>imap.gmail.com (me@gmail.com)</c>.</summary>
    string TargetOf(Credential credential);

    /// <summary>The functions for the model, for the granted credentials of this kind (one or more): each names the connection in an argument (<see cref="ToolOffer.CredentialArg"/>).</summary>
    IEnumerable<ToolOffer> Offer(IReadOnlyList<Credential> granted);

    /// <summary>What the rules say about a call of <paramref name="tool"/> with these arguments on <paramref name="credential"/> (pure).</summary>
    ConnectorPlan Plan(Agent agent, string tool, Credential credential, JsonObject args);

    /// <summary>
    /// The same for a call that may name files: <paramref name="files"/> are those of the conversation, so the approval can show their names and sizes and an id that
    /// is none of them is refused. A connector whose tools take no files leaves this alone. This is the one the agent runner asks.
    /// </summary>
    ConnectorPlan Plan(Agent agent, string tool, Credential credential, JsonObject args, IReadOnlyList<ChatFile> files) => Plan(agent, tool, credential, args);

    Task<ToolOutcome> RunAsync(string tool, UnlockedCredential credential, JsonObject args, ToolContext context, CancellationToken ct);

    /// <summary>Whether the connector answers with what is stored (the Test button of its page).</summary>
    Task<ConnectorTest> TestAsync(UnlockedCredential credential, CancellationToken ct);
}

/// <summary>The connectors MatAi has, by kind and by tool.</summary>
public sealed class ConnectorRegistry
{
    private readonly Dictionary<CredentialKind, IConnector> _byKind;
    private readonly Dictionary<string, IConnector> _byTool;

    public ConnectorRegistry(IEnumerable<IConnector> connectors)
    {
        All = connectors.OrderBy(c => c.Kind).ToList();
        _byKind = All.ToDictionary(c => c.Kind);
        _byTool = All.SelectMany(c => c.Tools.Select(t => (t, c))).ToDictionary(x => x.t, x => x.c, StringComparer.Ordinal);
    }

    public IReadOnlyList<IConnector> All { get; }

    public IConnector? For(CredentialKind kind) => _byKind.GetValueOrDefault(kind);

    public IConnector? ForTool(string tool) => _byTool.GetValueOrDefault(tool);
}

/// <summary>What the connectors share: the function definitions and reading the arguments.</summary>
public static class ConnectorTools
{
    public static JsonObject Function(string name, string description, JsonObject properties, params string[] required) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
                ["additionalProperties"] = false,
            },
        },
    };

    /// <summary>The argument that names the connection: the granted credentials as an enum.</summary>
    public static JsonObject Connection(IEnumerable<Credential> granted, string description)
        => new() { ["type"] = "string", ["description"] = description, ["enum"] = new JsonArray(granted.Select(c => (JsonNode)c.Name).ToArray()) };

    public static JsonObject String(string description) => new() { ["type"] = "string", ["description"] = description };

    public static JsonObject Integer(string description) => new() { ["type"] = "integer", ["description"] = description };

    public static JsonObject Boolean(string description) => new() { ["type"] = "boolean", ["description"] = description };

    public static JsonObject Strings(string description) => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = description };

    /// <summary>The list of the granted connections with their notes, for a tool's description.</summary>
    public static string List(IEnumerable<Credential> granted, Func<Credential, string> target)
        => string.Join("; ", granted.Select(c => $"{c.Name} = {target(c)}{(c.Note is { } n ? " (" + n + ")" : string.Empty)}"));

    public static string Text(JsonObject args, string key)
        => args[key] switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            JsonValue v => v.ToJsonString(),
            _ => string.Empty,
        };

    /// <summary>A whole number argument: a number of any type, or a text with one (<c>"7"</c>); null otherwise.</summary>
    public static int? Int(JsonObject args, string key)
    {
        if (args[key] is not JsonValue v)
        {
            return null;
        }

        if (v.TryGetValue<int>(out var n))
        {
            return n;
        }

        var text = v.TryGetValue<string>(out var s) ? s.Trim() : v.ToJsonString();
        return int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out n) ? n
            : double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && d == Math.Floor(d) && d is >= int.MinValue and <= int.MaxValue ? (int)d : null;
    }

    public static bool Bool(JsonObject args, string key)
        => args[key] is JsonValue v && ((v.TryGetValue<bool>(out var b) && b) || (v.TryGetValue<string>(out var s) && s is "true" or "1"));

    /// <summary>A list argument: an array of strings, or one string with commas.</summary>
    public static IReadOnlyList<string> List(JsonObject args, string key)
        => args[key] switch
        {
            JsonArray a => a.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : string.Empty).Where(s => s.Length > 0).ToList(),
            JsonValue v when v.TryGetValue<string>(out var s) => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            _ => [],
        };

    /// <summary>The ids of files in an argument: an array of numbers (or of texts with one), one number, or a text with commas; what is no id is 0.</summary>
    public static IReadOnlyList<long> Ids(JsonObject args, string key)
    {
        static long One(string text) => long.TryParse(text.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : 0;
        static IEnumerable<long> Of(JsonNode? node) => node is JsonValue v
            ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString()).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(One)
            : [];
        return (args[key] is JsonArray a ? a.SelectMany(Of) : Of(args[key])).Distinct().ToList();
    }

    /// <summary>A list of ids of files.</summary>
    public static JsonObject Files(string description) => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" }, ["description"] = description };

    public static string Cut(string text, int max) => text.Length <= max ? text : text[..max];
}
