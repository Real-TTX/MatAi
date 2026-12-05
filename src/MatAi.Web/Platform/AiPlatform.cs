using System.Text.Json;
using MatAi.Core;
using MatAi.Core.Activity;
using MatAi.Core.Assistants;
using MatAi.Core.Chat;
using MatAi.Core.Configuration;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Core.Users;
using MatAi.Web.Support;
using MatPlatform;

namespace MatAi.Web.Platform;

/// <summary>
/// MatAi as an app of the platform contract (MatDesign docs/PLATFORM.md) on the shared package MatPlatform (the folder <c>MatPlatform/</c>, a copy): how MatOS
/// shows it (<see cref="Describe"/>: tiles, the few settings, buttons), its values and what the buttons do. The values come from the services of Core; this class
/// is the web layer and never touches the database. Texts are German, or English when the caller asks for it with <c>Accept-Language</c>.
/// </summary>
public sealed class AiPlatform(
    UsageService usage,
    ProfileService profiles,
    ClientService clients,
    ConversationService conversations,
    AssistantService assistants,
    SystemConfigService config,
    DatabaseService database,
    ActivityService activity,
    VirtualModelService models,
    UserService users) : IMatPlatformState, IMatPlatformConfiguration, IMatPlatformActions, IMatPlatformHealth, IMatPlatformWidgets
{
    /// <summary>The widget of the home screen with the person's last chats (a <c>list</c>).</summary>
    public const string RecentChatsWidget = "recentChats";

    public static void Describe(MatPlatformBuilder o)
    {
        var T = o.T;
        o.App(Ui.App.Id, Ui.App.Name, T("Die KI-Engine der Mat-Familie: ein OpenAI-kompatibles Gateway, Chat und öffentliche Assistenten", "The AI engine of the Mat family: an OpenAI-compatible gateway, a chat and public assistants"),
            AppVersion.Current, "/img/logo.svg", Ui.App.Accent);

        o.Page("overview", T("Übersicht", "Overview"), "dashboard",
            MatSection.Tiles("requests24h", "tokensMonth", "costMonth", "failingProfiles"),
            new MatSection("tiles", ["clients", "conversations", "assistants"], T("Nutzung", "In use")),
            MatSection.Actions("open", "chatPage", "profilesPage", "modelsPage", "usagePage", "testProfiles"));
        o.Page("settings", T("Einstellungen", "Settings"), "settings",
            MatSection.Form(T("Allgemein", "General"), "instanceName", "publicUrl", "defaultChatModel"),
            MatSection.Form(T("Funktionen", "Features"), "chatEnabled", "assistantsEnabled"),
            MatSection.Form(T("Aufbewahrung und Zeit", "Retention and time"), "promptLogDays", "usageRetentionMonths", "requestTimeoutSeconds", "sessionLifetimeDays"));

        o.Tile(new MatStateItem("requests24h", T("Anfragen (24 h)", "Requests (24 h)")) { Icon = "activity" });
        o.Tile(new MatStateItem("tokensMonth", T("Tokens diesen Monat", "Tokens this month")) { Icon = "bar-chart" });
        o.Tile(new MatStateItem("costMonth", T("Kosten diesen Monat", "Cost this month")) { Icon = "dollar", Unit = "USD", Decimals = 2 });
        o.Tile(new MatStateItem("failingProfiles", T("Profile mit Fehler", "Failing profiles")) { Icon = "plug", ErrorAbove = 0 });
        o.Tile(new MatStateItem("clients", T("Clients (Apps)", "Clients (apps)")) { Icon = "key" });
        o.Tile(new MatStateItem("conversations", T("Unterhaltungen", "Conversations")) { Icon = "message-square" });
        o.Tile(new MatStateItem("assistants", T("Öffentliche Assistenten", "Public assistants")) { Icon = "sparkles" });

        o.Field(new MatField("instanceName", T("Name", "Name"), "text") { Required = true, Max = 80, Hint = T("Im Menü und auf der Anmeldeseite.", "Shown in the menu and on the sign-in page.") });
        o.Field(new MatField("publicUrl", T("Öffentliche Adresse", "Public address"), "url")
        {
            Placeholder = "https://ai.example.com",
            Hint = T("Für das Widget der Assistenten auf anderen Seiten. Leer: die Adresse der Anfrage.", "For the widget of the assistants on other sites. Empty: the address of the request."),
        });
        o.Field(new MatField("defaultChatModel", T("Modell neuer Unterhaltungen", "Model of new conversations"), "text")
        {
            Required = true, Max = 64, Pattern = "^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$",
            Hint = T("Der Name eines Chat-Modells unter Virtuelle Modelle (default, fast …).", "The name of a chat model under Virtual models (default, fast …)."),
        });
        o.Field(new MatField("chatEnabled", T("Chat für angemeldete Personen", "Chat for signed-in people"), "bool"));
        o.Field(new MatField("assistantsEnabled", T("Öffentliche Assistenten antworten", "Public assistants answer"), "bool")
        {
            Hint = T("Aus: kein Assistent antwortet Besuchern.", "Off: no assistant answers visitors."),
        });
        o.Field(new MatField("promptLogDays", T("Protokollierte Prompts (Tage)", "Logged prompts (days)"), "number")
        {
            Required = true, Min = SystemConfigService.MinPromptLogDays, Max = SystemConfigService.MaxPromptLogDays,
            Hint = T("Nur für Clients mit Prompt-Protokoll (aus, bis man es einschaltet).", "Only for clients with prompt logging (off until switched on)."),
        });
        o.Field(new MatField("usageRetentionMonths", T("Nutzungsdaten (Monate)", "Usage data (months)"), "number") { Required = true, Min = SystemConfigService.MinUsageMonths, Max = SystemConfigService.MaxUsageMonths });
        o.Field(new MatField("requestTimeoutSeconds", T("Wartezeit je Anbieter (Sekunden)", "Wait per provider (seconds)"), "number")
        {
            Required = true, Min = SystemConfigService.MinTimeoutSeconds, Max = SystemConfigService.MaxTimeoutSeconds,
            Hint = T("Danach versucht MatAi das nächste Profil.", "After that MatAi tries the next profile."),
        });
        o.Field(new MatField("sessionLifetimeDays", T("Angemeldet bleiben (Tage)", "Stay signed in (days)"), "number") { Required = true, Min = SystemConfigService.MinSessionDays, Max = SystemConfigService.MaxSessionDays });

        o.LinkAction("open", T("MatAi öffnen", "Open MatAi"), "external", "/");
        o.LinkAction("profilesPage", T("Profile", "Profiles"), "plug", "/Profiles");
        o.LinkAction("modelsPage", T("Virtuelle Modelle", "Virtual models"), "layers", "/Models");
        o.LinkAction("usagePage", T("Nutzung", "Usage"), "bar-chart", "/Usage");
        o.LinkAction("chatPage", Ui.Chat.Name, "message-square", Ui.Chat.Path);
        o.PostAction("testProfiles", T("Alle Profile testen", "Test all profiles"), "refresh");

        // The home screen of MatOS (contract 2, contributes): two icons instead of MatAi's one. AI Chat, the chat as an app of its own with its own picture and
        // accent, for everyone who may use MatAi; MatAi itself, the gateway, for its administrators. A shell that knows the person's role reads roles, one that does
        // not reads audience. The person's last chats are a list widget for the person who looks (MatOS shows it once it asks an app on a person's behalf).
        o.Launcher("chat", Ui.Chat.Name, Ui.Chat.Icon, Ui.Chat.Path, accent: Ui.Chat.Accent);
        o.QuickAction("chat", T("Neuer Chat", "New chat"), "edit", Ui.Chat.Path);
        o.Launcher("matai", Ui.App.Name, "/img/logo.svg", "/Overview", audience: MatAudience.Admin, accent: Ui.App.Accent, roles: ["admin"]);
        o.QuickAction("matai", T("Virtuelle Modelle", "Virtual models"), "layers", "/Models");
        o.QuickAction("matai", T("Nutzung", "Usage"), "bar-chart", "/Usage");
        o.QuickAction("matai", T("Agenten", "Agents"), "wrench", "/Agents");
        o.QuickAction("matai", T("Konnektoren", "Connectors"), "network", "/Credentials");
        o.Widget(new MatWidget(RecentChatsWidget, T("Letzte Chats", "Recent chats"), MatWidgetKinds.List, "medium")
        {
            Icon = "message-square", Url = Ui.Chat.Path, Audience = MatAudience.Person,
        });

        o.Role("admin", T("Administrator", "Administrator"));
        o.Role("user", T("Benutzer (Chat)", "User (chat)"));
        // Contract 2: the OpenAI-compatible gateway of the other apps (a binding is a client: AiBindings), the sign-in through MatIdentity, the mail through MatSMTP.
        o.Provides(MatCapabilities.AiOpenAi, label: T("KI für", "AI for"));
        // The MCP tools of an app for the agents (a binding is an MCP server credential of the vault: AiToolBindings); MatOS binds its own /mcp this way.
        o.Provides(AiToolBindings.Capability, label: T("Werkzeuge für die Agenten von", "Tools for the agents from"));
        o.Consumes(MatCapabilities.IdentityOidc, optional: true);
        // The reports of the automations by mail (MATSMTP_*): without it they are only on the run's page.
        o.Consumes(MatCapabilities.MailSmtp, optional: true);
    }

    /// <summary>
    /// The person's last chats (newest first) for the widget <see cref="RecentChatsWidget"/>: only for a person's own token of MatIdentity, whose subject names a person
    /// of MatAi; a machine (the key of the platform, a client's own token) gets an empty list, never anyone's chats.
    /// </summary>
    public async Task<IReadOnlyList<MatWidgetItem>?> GetWidgetAsync(string id, MatPlatformCall call, CancellationToken ct)
    {
        if (id != RecentChatsWidget)
        {
            return null;
        }

        if (MatApiAccess.IsMachine(call.Http) || await users.FindByExternalSubjectAsync(call.Caller, ct) is not { } person)
        {
            return [];
        }

        return (await conversations.RecentAsync(person.Id, 8, ct))
            .Select(c => new MatWidgetItem(c.Title)
            {
                Icon = c.AgentId is null ? "message-square" : "wrench",
                Url = $"{Ui.Chat.Path}?c={c.Id}",
                Time = new DateTimeOffset(DateTime.SpecifyKind(c.LastMessageUtc, DateTimeKind.Utc)),
            })
            .ToList();
    }

    public async Task<IReadOnlyList<MatHealthCheck>> CheckHealthAsync(MatPlatformCall call, CancellationToken ct)
    {
        var checks = new List<MatHealthCheck>
        {
            await database.CanReadAsync(ct)
                ? new MatHealthCheck("database", "ok")
                : new MatHealthCheck("database", "down", call.T("Die Datenbank ist nicht lesbar.", "The database cannot be read.")),
        };

        var failing = await profiles.CountFailingAsync(ct);
        checks.Add(failing > 0
            ? new MatHealthCheck("profiles", "degraded", call.T($"{failing} Profil(e) mit Fehler.", $"{failing} profile(s) failing."))
            : new MatHealthCheck("profiles", "ok"));
        return checks;
    }

    public async Task<IReadOnlyDictionary<string, MatStateValue>> GetStateAsync(MatPlatformCall call, CancellationToken ct)
    {
        var summary = await usage.SummaryAsync(ct);
        var failing = await profiles.CountFailingAsync(ct);
        return new Dictionary<string, MatStateValue>
        {
            ["requests24h"] = new(summary.Requests24h, summary.Failed24h > 0 ? "warn" : null, summary.Failed24h > 0 ? call.T($"{summary.Failed24h} fehlgeschlagen", $"{summary.Failed24h} failed") : null),
            ["tokensMonth"] = new(summary.TokensThisMonth),
            ["costMonth"] = new(Math.Round(summary.CostThisMonthMicros / 1_000_000d, 2)),
            ["failingProfiles"] = new(failing, failing > 0 ? "error" : null),
            ["clients"] = new(await clients.CountAsync(ct)),
            ["conversations"] = new(await conversations.CountAsync(ct)),
            ["assistants"] = new(await assistants.CountPublicAsync(ct)),
        };
    }

    public async Task<IReadOnlyDictionary<string, object?>> GetConfigurationAsync(MatPlatformCall call, CancellationToken ct)
    {
        var c = await config.GetAsync(ct);
        return new Dictionary<string, object?>
        {
            ["instanceName"] = c.InstanceName,
            ["publicUrl"] = c.PublicUrl,
            ["defaultChatModel"] = c.DefaultChatModel,
            ["chatEnabled"] = c.ChatEnabled,
            ["assistantsEnabled"] = c.AssistantsEnabled,
            ["promptLogDays"] = c.PromptLogDays,
            ["usageRetentionMonths"] = c.UsageRetentionMonths,
            ["requestTimeoutSeconds"] = c.RequestTimeoutSeconds,
            ["sessionLifetimeDays"] = c.SessionLifetimeDays,
        };
    }

    public async Task<IReadOnlyDictionary<string, string>> ConfigureAsync(IReadOnlyDictionary<string, JsonElement> values, MatPlatformCall call, CancellationToken ct)
    {
        // MatPlatform has checked the types and ranges against the definition; SystemConfigService has the rules of the Settings page too.
        var before = await config.GetAsync(ct);
        var c = await config.GetAsync(ct);
        foreach (var (key, value) in values)
        {
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            switch (key)
            {
                case "instanceName": c.InstanceName = text ?? string.Empty; break;
                case "publicUrl": c.PublicUrl = text; break;
                case "defaultChatModel": c.DefaultChatModel = text ?? string.Empty; break;
                case "chatEnabled": c.ChatEnabled = value.ValueKind == JsonValueKind.True; break;
                case "assistantsEnabled": c.AssistantsEnabled = value.ValueKind == JsonValueKind.True; break;
                case "promptLogDays": c.PromptLogDays = value.GetInt32(); break;
                case "usageRetentionMonths": c.UsageRetentionMonths = value.GetInt32(); break;
                case "requestTimeoutSeconds": c.RequestTimeoutSeconds = value.GetInt32(); break;
                case "sessionLifetimeDays": c.SessionLifetimeDays = value.GetInt32(); break;
            }
        }

        // A new model of new conversations must be a chat model that exists (the field is text: the definition is static and cannot list them).
        var chatModels = (await models.ChoicesAsync(ModelKind.Chat, ct)).Select(m => m.Name).ToList();
        var errors = await config.SaveAsync(c, chatModels, ct);
        if (errors.Count == 0 && SystemConfigService.Changes(before, c) is { Count: > 0 } changed)
        {
            await activity.WriteAsync(ActivityKind.SettingsChanged, call.Caller, "Through the platform API: " + string.Join(", ", changed), ct: ct);
        }

        return errors;
    }

    public async Task<MatActionResult?> RunActionAsync(string id, MatPlatformCall call, CancellationToken ct)
    {
        if (id != "testProfiles")
        {
            return null;
        }

        var all = (await profiles.ListAsync(ct)).Where(p => p.Enabled).ToList();
        if (all.Count == 0)
        {
            return new MatActionResult(false, call.T("Es gibt noch kein Profil.", "There is no profile yet."));
        }

        var failed = new List<string>();
        foreach (var profile in all)
        {
            var test = await profiles.TestAsync(profile.Id, ct);
            if (!test.Ok)
            {
                failed.Add($"{profile.Name}: {test.Message}");
            }
        }

        await activity.WriteAsync(ActivityKind.ProfileTested, call.Caller, $"All profiles through the platform API: {all.Count - failed.Count} of {all.Count} ok", ct: ct);
        return failed.Count == 0
            ? new MatActionResult(true, call.T($"Alle {all.Count} Profile antworten.", $"All {all.Count} profiles answer."))
            : new MatActionResult(false, string.Join(" · ", failed));
    }
}
