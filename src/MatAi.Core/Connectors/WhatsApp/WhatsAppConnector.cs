using System.Security.Cryptography;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Entities;
using static MatAi.Core.Connectors.ConnectorTools;

namespace MatAi.Core.Connectors.WhatsApp;

/// <summary>
/// A WhatsApp Business number through Meta's official Cloud API: <c>whatsapp_send</c> sends a text and waits for a person unless the agent's list allows the
/// number (<c>whatsapp_send 4917*</c>); a message to the number arrives at MatAi's webhook (<c>/hooks/whatsapp/{id}</c>, signed with the app secret) and can
/// start an automation, whose answer can go back. WhatsApp's own rule: a free text only within 24 hours of the person's last message.
/// </summary>
public sealed class WhatsAppConnector : IConnector
{
    public const string Send = "whatsapp_send";
    public const string DefaultApi = "https://graph.facebook.com/v21.0";
    private const string Arg = "whatsapp";

    private readonly IWhatsAppClient _client;

    public WhatsAppConnector(IWhatsAppClient client) => _client = client;

    public CredentialKind Kind => CredentialKind.WhatsApp;

    public string Label => "WhatsApp";

    public string Summary => "WhatsApp: a business number of Meta's Cloud API (send, and messages start automations)";

    public IReadOnlyList<string> Tools { get; } = [Send];

    public IReadOnlyList<ConnectorField> Fields { get; } =
    [
        new("phoneNumberId", "Phone number ID")
        {
            Required = true, Mono = true, MaxLength = 40,
            Hint = "Meta for Developers → your app → WhatsApp → API Setup: the ID of the number (not the number itself).",
        },
        new("accessToken", "Access token", ConnectorFieldType.Secret)
        {
            SecretSlot = 1, Required = true,
            Hint = "A permanent token of a system user with whatsapp_business_messaging (Business settings → System users). Encrypted, never shown again.",
        },
        new("appSecret", "App secret", ConnectorFieldType.Secret)
        {
            SecretSlot = 2,
            Hint = "App settings → Basic. MatAi checks with it that a message really comes from Meta; without it the webhook takes no messages.",
        },
        new("verifyToken", "Verify token")
        {
            Mono = true, MaxLength = 100,
            Hint = "Meta asks for it with the webhook's address (this page shows both after saving). Empty: MatAi makes one.",
        },
        new("apiBase", "Graph API address", ConnectorFieldType.Url) { Mono = true, Default = DefaultApi, Hint = "Leave it as it is unless Meta names another version." },
    ];

    public void Validate(ConnectorSettings settings, SecretState secrets, Credential? current, List<(string Field, string Message)> errors)
    {
        if (settings["phoneNumberId"] is not { } id || !id.All(char.IsAsciiDigit) || id.Length is < 5 or > 30)
        {
            errors.Add(("phoneNumberId", "Enter the phone number ID: digits only, from Meta's API Setup."));
        }

        if (!secrets.Secret)
        {
            errors.Add(("accessToken", "Enter the access token."));
        }

        if (settings["apiBase"] is { } api && (!Uri.TryCreate(api, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")))
        {
            errors.Add(("apiBase", "Enter the address with https://."));
        }

        settings["apiBase"] ??= DefaultApi;
        if (settings["verifyToken"] is { } token && (token.Length < 8 || token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))))
        {
            errors.Add(("verifyToken", "At least 8 characters without spaces, or empty."));
        }

        settings["verifyToken"] ??= RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 32);
    }

    public string TargetOf(Credential credential) => "WhatsApp " + ConnectorSettings.Of(credential).Get("phoneNumberId", "?");

    public static WhatsAppAccount AccountOf(UnlockedCredential credential)
    {
        var s = ConnectorSettings.Of(credential.Credential);
        return new WhatsAppAccount(s.Get("apiBase", DefaultApi), s.Get("phoneNumberId", string.Empty), credential.Secret ?? string.Empty);
    }

    public IEnumerable<ToolOffer> Offer(IReadOnlyList<Credential> granted)
    {
        yield return new ToolOffer(Send, Send, Function(Send,
            $"Send a WhatsApp message (text) from a business number. Numbers: {ConnectorTools.List(granted, TargetOf)}. WhatsApp takes a free text only within 24 hours of the person's last message. Waits for a person unless allowed.",
            new JsonObject
            {
                [Arg] = Connection(granted, "The WhatsApp number to send from."),
                ["to"] = String("The recipient's number with the country code, e.g. 4917012345678."),
                ["text"] = String("The message (at most 4,096 characters)."),
            },
            Arg, "to", "text"), Kind: Kind, CredentialArg: Arg);
    }

    public ConnectorPlan Plan(Agent agent, string tool, Credential credential, JsonObject args)
    {
        var to = Text(args, "to");
        var text = Text(args, "text");
        if (!WhatsAppNumbers.IsNumber(to))
        {
            return new ConnectorPlan(ToolDecision.Refuse("The number must have the country code and 8 to 15 digits, e.g. 4917012345678."), Cut(to, 100), TargetOf(credential));
        }

        if (text.Trim().Length == 0)
        {
            return new ConnectorPlan(ToolDecision.Refuse("The message is empty."), Cut(to, 100), TargetOf(credential));
        }

        var number = WhatsAppNumbers.Normalize(to);
        return new ConnectorPlan(ToolRules.Connector(agent, tool, ToolEffect.Change, number), Cut($"to {number}: {text}", 8000), TargetOf(credential));
    }

    public async Task<ToolOutcome> RunAsync(string tool, UnlockedCredential credential, JsonObject args, ToolContext context, CancellationToken ct)
    {
        var result = await _client.SendTextAsync(AccountOf(credential), WhatsAppNumbers.Normalize(Text(args, "to")), Text(args, "text"), context.Timeout, ct);
        return result.Ok
            ? new ToolOutcome(ToolRunStatus.Done, $"Sent to {WhatsAppNumbers.Normalize(Text(args, "to"))} (id {result.MessageId}).", result.Status)
            : new ToolOutcome(ToolRunStatus.Failed, result.Error ?? "WhatsApp refused the message.", result.Status);
    }

    public async Task<ConnectorTest> TestAsync(UnlockedCredential credential, CancellationToken ct)
    {
        var result = await _client.DescribeAsync(AccountOf(credential), TimeSpan.FromSeconds(15), ct);
        if (!result.Ok)
        {
            return new ConnectorTest(false, result.Error ?? "WhatsApp did not answer.");
        }

        return new ConnectorTest(true, $"Meta knows the number: {result.MessageId}."
            + (string.IsNullOrEmpty(credential.Secret2) ? " Enter the app secret, or the webhook takes no messages." : string.Empty));
    }
}
