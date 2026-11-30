using System.Globalization;
using MatAi.Core.Activity;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Prices;

/// <summary>The price table: dollars per million tokens per real model (an exact name, or a prefix ending in *). The usage turns tokens into a cost estimate with it.</summary>
public class IndexModel : PageModel
{
    private readonly UsageService _usage;
    private readonly VirtualModelService _models;
    private readonly ActivityService _activity;

    public IndexModel(UsageService usage, VirtualModelService models, ActivityService activity)
    {
        _usage = usage;
        _models = models;
        _activity = activity;
    }

    public IReadOnlyList<Price> Prices { get; private set; } = [];

    /// <summary>The real models of the routes that have no price of their own yet (a ChatGPT account costs nothing): the suggestions of the new row.</summary>
    public IReadOnlyList<string> Unpriced { get; private set; } = [];

    public string? ErrorMessage { get; private set; }

    public Task OnGetAsync() => LoadAsync();

    private async Task LoadAsync()
    {
        Prices = await _usage.PricesAsync(HttpContext.RequestAborted);
        // A model counts as priced the way the cost is found: its own name or a prefix price ("gpt-4o*").
        Unpriced = (await _models.ListAsync(HttpContext.RequestAborted)).SelectMany(m => m.Routes)
            .Where(r => r.Profile is { } p && !MatAi.Core.Providers.ProviderDefaults.IsAccount(p.Kind) && UsageService.PriceOf(Prices, r.Model) is null)
            .Select(r => r.Model).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IActionResult> OnPostSaveAsync(long? priceId, string? model, string? input, string? output)
    {
        var error = !TryMoney(input, out var i) || !TryMoney(output, out var o)
            ? "Enter the prices as numbers like 0.15."
            : await _usage.SavePriceAsync(priceId, model ?? string.Empty, i, o, HttpContext.RequestAborted);
        if (error is not null)
        {
            ErrorMessage = error;
            await LoadAsync();
            return Page();
        }

        await _activity.WriteAsync(ActivityKind.PricesChanged, User.GetUsername(), $"{model}: {input} / {output}", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = "Price saved.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDeleteAsync(long priceId)
    {
        await _usage.DeletePriceAsync(priceId, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.PricesChanged, User.GetUsername(), "A price deleted", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = "Price deleted.";
        return RedirectToPage();
    }

    private static bool TryMoney(string? text, out decimal value)
        => decimal.TryParse((text ?? string.Empty).Trim().Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out value);
}
