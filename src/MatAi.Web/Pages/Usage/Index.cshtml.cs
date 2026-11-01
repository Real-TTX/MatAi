using System.Globalization;
using MatAi.Core.Gateway;
using MatAi.Web.Controls;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Usage;

/// <summary>
/// The usage of a month as tables with a bar per row (charts as tables): per client (and the chat and the assistants), per virtual model, per day. A client or a
/// virtual model narrows it. Never the content of a request.
/// </summary>
public class IndexModel : PageModel
{
    private readonly UsageService _usage;
    private readonly ClientService _clients;
    private readonly VirtualModelService _models;

    public IndexModel(UsageService usage, ClientService clients, VirtualModelService models)
    {
        _usage = usage;
        _clients = clients;
        _models = models;
    }

    [BindProperty(SupportsGet = true)]
    public string By { get; set; } = "client";

    [BindProperty(SupportsGet = true)]
    public string? Month { get; set; }

    [BindProperty(SupportsGet = true, Name = "client")]
    public long? ClientId { get; set; }

    [BindProperty(SupportsGet = true, Name = "model")]
    public string? ModelName { get; set; }

    public IReadOnlyList<UsageRow> Rows { get; private set; } = [];

    public IReadOnlyList<(string Value, string Label)> Months { get; private set; } = [];

    public IReadOnlyList<(long Id, string Name)> ClientOptions { get; private set; } = [];

    public IReadOnlyList<string> ModelOptions { get; private set; } = [];

    public string MonthLabel { get; private set; } = string.Empty;

    public long MaxTokens => Rows.Count == 0 ? 0 : Rows.Max(r => r.TotalTokens);

    public TabBarModel Tabs => new()
    {
        Tabs =
        [
            new TabItem { Title = "Per client", Href = LinkTo("client"), Active = By == "client", Icon = "key" },
            new TabItem { Title = "Per virtual model", Href = LinkTo("model"), Active = By == "model", Icon = "layers" },
            new TabItem { Title = "Per day", Href = LinkTo("day"), Active = By == "day", Icon = "calendar" },
        ],
    };

    public async Task OnGetAsync()
    {
        By = By is "model" or "day" ? By : "client";
        var current = _usage.MonthStart();
        Months = Enumerable.Range(0, 13).Select(i => current.AddMonths(-i)).Select(d => (d.ToString("yyyy-MM", CultureInfo.InvariantCulture), d.ToString("MMMM yyyy", CultureInfo.InvariantCulture))).ToList();
        var start = DateTime.TryParseExact(Month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc)
            : current;
        Month = start.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        MonthLabel = start.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
        ClientOptions = (await _clients.ListAsync(HttpContext.RequestAborted)).Select(c => (c.Id, c.DisplayName)).ToList();
        ModelOptions = await _models.NamesAsync(HttpContext.RequestAborted);
        Rows = await _usage.ReportAsync(By, start, start.AddMonths(1), ClientId, string.IsNullOrWhiteSpace(ModelName) ? null : ModelName, HttpContext.RequestAborted);
    }

    /// <summary>The address of the page with another grouping and everything else kept.</summary>
    public string LinkTo(string by)
    {
        var query = new List<string> { "by=" + by };
        if (!string.IsNullOrEmpty(Month))
        {
            query.Add("month=" + Uri.EscapeDataString(Month));
        }

        if (ClientId is { } client)
        {
            query.Add("client=" + client.ToString(CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrEmpty(ModelName))
        {
            query.Add("model=" + Uri.EscapeDataString(ModelName));
        }

        return "/Usage?" + string.Join("&", query);
    }
}
