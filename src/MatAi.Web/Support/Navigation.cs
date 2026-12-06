using System.Globalization;
using System.Text.RegularExpressions;

namespace MatAi.Web.Support;

/// <summary>
/// A badge at the right end of a menu item (SHELL-14): a count, or a dot for "something new" (empty text). <see cref="Tone"/> is one of
/// accent, ok, warn, error, info, plain and follows the meaning of the status colours (COLOR-03). <see cref="Label"/> is what a screen reader says.
/// </summary>
public sealed record NavBadge(string Text, string Tone = "accent", string? Label = null)
{
    public bool IsDot => Text.Length == 0;

    /// <summary>A count; above 99 it reads "99+".</summary>
    public static NavBadge Count(int number, string tone = "accent", string? label = null)
        => new(number > 99 ? "99+" : number.ToString(CultureInfo.InvariantCulture), tone, label);

    public string Classes()
        => "mat-nav__badge" + (Tone == "accent" ? string.Empty : $" mat-nav__badge--{Tone}") + (IsDot ? " mat-nav__badge--dot" : string.Empty);
}

/// <summary>An item of the menu.</summary>
public sealed record NavItem(string Title, string? Href, string? Icon, NavBadge? Badge = null)
{
    public string Key => Regex.Replace(Title.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
}

public sealed record NavGroup(string? Title, IReadOnlyList<NavItem> Items);

/// <summary>
/// One menu of the switcher (MatDesign SHELL-15): an id, its name and icon, its groups. The chat's menu has no groups: its panel is the list of the person's chats
/// (Pages/Shared/_ChatNav).
/// </summary>
public sealed record NavSet(string Id, string Title, string Icon, IReadOnlyList<NavGroup> Groups);

/// <summary>The menus of MatAi and which item belongs to the current address.</summary>
public static class Navigation
{
    public const string ChatSet = "chat";
    public const string AgentsSet = "agents";
    public const string AdminSet = "admin";

    /// <summary>
    /// The menus of the switcher: Chat (the person's chats, as in ChatGPT) for everyone; an administrator also Agents (agents, automations with a badge
    /// for the runs that wait for an approval, the connectors of the vault, the tool log) and Administration (the overview, the gateway, the public assistants,
    /// people, activity, connections, settings; a badge warns about failing profiles). One menu: no switcher.
    /// </summary>
    public static IReadOnlyList<NavSet> Sets(bool isAdmin, int failingProfiles, int waitingRuns = 0)
    {
        var sets = new List<NavSet> { new(ChatSet, "Chat", "message-square", []) };
        if (!isAdmin)
        {
            return sets;
        }

        sets.Add(new(AgentsSet, "Agents", "wrench", For(true, failingProfiles, waitingRuns).Where(g => g.Title == "Agents").Select(g => g with { Title = null }).ToList()));
        sets.Add(new(AdminSet, "Administration", "settings", For(true, failingProfiles, waitingRuns).Where(g => g.Title != "Agents").ToList()));
        return sets;
    }

    /// <summary>The menu an address belongs to: the chat and the account are the chat's, the agents' pages the agents', the rest the administration's.</summary>
    public static string SetOf(string path, bool isAdmin)
    {
        if (!isAdmin || path == "/" || Under(path, "/Chat") || Under(path, "/Account"))
        {
            return ChatSet;
        }

        return Under(path, "/Agents") || Under(path, "/Automations") || Under(path, "/Credentials") ? AgentsSet : AdminSet;
    }

    /// <summary>The groups of the agents' and the administration's menus (an administrator's): the overview first, the gateway, the agents, the public assistants, the administration.</summary>
    public static IReadOnlyList<NavGroup> For(bool isAdmin, int failingProfiles, int waitingRuns = 0)
    {
        var groups = new List<NavGroup>();
        if (isAdmin)
        {
            groups.Add(new(null, [new("Overview", "/Overview", "dashboard")]));
            groups.Add(new("Gateway", [
                new("Profiles", "/Profiles", "plug", failingProfiles > 0 ? NavBadge.Count(failingProfiles, "error", failingProfiles == 1 ? "failing profile" : "failing profiles") : null),
                new("Virtual models", "/Models", "layers"),
                new("Routing", "/Policies", "route"),
                new("Clients", "/Clients", "key"),
                new("Usage", "/Usage", "bar-chart"),
                new("Prices", "/Prices", "dollar"),
            ]));
            groups.Add(new("Agents", [
                new("Agents", "/Agents", "wrench"),
                new("Automations", "/Automations", "clock", waitingRuns > 0 ? NavBadge.Count(waitingRuns, "warn", waitingRuns == 1 ? "run waits for approval" : "runs wait for approval") : null),
                new("Connectors", "/Credentials", "network"),
                new("Tool log", "/Agents/Runs", "terminal"),
            ]));
            groups.Add(new("Public", [new("Assistants", "/Assistants", "sparkles")]));
            groups.Add(new("Administration", [
                new("People", "/Users", "users"),
                new("Activity", "/Activity", "activity"),
                new("Connections", "/Connections", "link"),
                new("Settings", "/Settings", "settings"),
            ]));
        }

        return groups;
    }

    private static bool Under(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>The menu address that belongs to <paramref name="path"/>: the same, or the longest one the path continues (<c>/Clients/Edit</c> belongs to <c>/Clients</c>).</summary>
    public static string? ActiveHref(IEnumerable<NavGroup> groups, string path)
        => groups.SelectMany(g => g.Items).Select(i => i.Href!)
            .Where(h => path.Equals(h, StringComparison.OrdinalIgnoreCase) || path.StartsWith(h + "/", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(h => h.Length)
            .FirstOrDefault();
}
