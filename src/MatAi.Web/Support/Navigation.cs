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

/// <summary>The menu of MatAi and which item belongs to the current address.</summary>
public static class Navigation
{
    /// <summary>
    /// What the signed-in person sees: the chat (when it is on); an administrator also the gateway (overview, profiles, virtual models, clients, usage, prices),
    /// the agents (agents, automations with a badge for the runs that wait for an approval, the connectors of the vault, the tool log), the public assistants and the administration (people, activity, settings). A badge warns about failing profiles.
    /// </summary>
    public static IReadOnlyList<NavGroup> For(bool isAdmin, bool chatEnabled, int failingProfiles, int waitingRuns = 0)
    {
        var groups = new List<NavGroup>();
        var top = new List<NavItem>();
        if (isAdmin)
        {
            top.Add(new("Overview", "/Overview", "dashboard"));
        }

        if (chatEnabled)
        {
            top.Add(new("Chat", "/", "message-square"));
        }

        groups.Add(new(null, top));
        if (isAdmin)
        {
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

    /// <summary>The menu address that belongs to <paramref name="path"/>: the same, or the longest one the path continues (<c>/Clients/Edit</c> belongs to <c>/Clients</c>).</summary>
    public static string? ActiveHref(IEnumerable<NavGroup> groups, string path)
        => groups.SelectMany(g => g.Items).Select(i => i.Href!)
            .Where(h => h == "/" ? path is "/" || path.StartsWith("/Chat", StringComparison.OrdinalIgnoreCase) : path.Equals(h, StringComparison.OrdinalIgnoreCase) || path.StartsWith(h + "/", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(h => h.Length)
            .FirstOrDefault();
}
