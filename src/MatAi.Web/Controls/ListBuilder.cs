namespace MatAi.Web.Controls;

/// <summary>Builds the list of a page from all its rows: the search of the toolbar, the filters the page applied, the page of the pager (rules LIST-02 to LIST-06).</summary>
public static class ListBuilder
{
    public const int PageSize = 15;

    /// <summary>
    /// <paramref name="filtered"/> are the rows after the page's filters; the search (<c>?q=</c>) is applied here with <paramref name="matches"/>. The toolbar counts
    /// <paramref name="total"/> rows in all.
    /// </summary>
    public static ListView<T> Build<T>(
        HttpRequest request,
        IEnumerable<T> filtered,
        int total,
        string id,
        string action,
        string label,
        (string One, string Many) noun,
        Func<T, string, bool> matches,
        IReadOnlyList<FilterField>? filters = null,
        IReadOnlyDictionary<string, string?>? keep = null)
    {
        var q = ListQuery.Text(request, "q");
        var rows = (q is null ? filtered : filtered.Where(r => matches(r, q))).ToList();
        var toolbar = new ToolbarModel
        {
            Id = id,
            Action = action,
            Label = label,
            Search = q,
            SearchPlaceholder = "Search " + noun.Many,
            SearchField = true,
            Filters = filters ?? [],
            Total = total,
            Matching = rows.Count,
            Noun = total == 1 ? noun.One : noun.Many,
            Keep = keep ?? new Dictionary<string, string?>(),
        };
        var (items, pager) = ListQuery.Slice(rows, request, PageSize, toolbar.UrlWithPage);
        return new ListView<T> { Items = items, Toolbar = toolbar, Pager = pager };
    }

    /// <summary>Contains, ignoring the case; a null text never matches.</summary>
    public static bool Has(string? text, string q) => text?.Contains(q, StringComparison.OrdinalIgnoreCase) == true;
}
