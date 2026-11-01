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
    private readonly ActivityService _activity;

    public IndexModel(UsageService usage, ActivityService activity)
    {
        _usage = usage;
        _activity = activity;
    }

    public IReadOnlyList<Price> Prices { get; private set; } = [];

    public string? ErrorMessage { get; private set; }

    public async Task OnGetAsync() => Prices = await _usage.PricesAsync(HttpContext.RequestAborted);

    public async Task<IActionResult> OnPostSaveAsync(long? priceId, string? model, string? input, string? output)
    {
        var error = !TryMoney(input, out var i) || !TryMoney(output, out var o)
            ? "Enter the prices as numbers like 0.15."
            : await _usage.SavePriceAsync(priceId, model ?? string.Empty, i, o, HttpContext.RequestAborted);
        if (error is not null)
        {
            ErrorMessage = error;
            Prices = await _usage.PricesAsync(HttpContext.RequestAborted);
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
