using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Html;

namespace MatAi.Web.Support;

/// <summary>Small helpers for the markup of the toolkit: icons, the logo tile, numbers.</summary>
public static partial class Ui
{
    [GeneratedRegex("^[a-z0-9-]+$")]
    private static partial Regex NameRegex();

    /// <summary>An icon from the page's inline sprite. The name must exist in <c>matui-icons.svg</c> (a unit test checks the pages).</summary>
    public static IHtmlContent Icon(string name, string? extraClass = null)
    {
        if (!NameRegex().IsMatch(name))
        {
            throw new ArgumentException($"'{name}' is not an icon name.", nameof(name));
        }

        var cls = string.IsNullOrEmpty(extraClass) ? "mat-icon" : $"mat-icon {extraClass}";
        return new HtmlString($"<svg class=\"{cls}\" aria-hidden=\"true\" focusable=\"false\"><use href=\"#mat-i-{name}\"></use></svg>");
    }

    /// <summary>
    /// The logo of MatAi in the tile of the toolkit (<c>mat-logo</c>): a flat tile in the accent with one glyph (IDENT-03), a speech bubble that holds a spark.
    /// The picture is the whole tile (with its own rounded corners), so the tile of the toolkit shows no colour behind it (<c>ai-logo</c>).
    /// </summary>
    public static IHtmlContent Logo(string size = "md")
        => new HtmlString($"<span class=\"mat-logo mat-logo--{size} ai-logo\" role=\"img\" aria-label=\"{App.Name}\"><img src=\"/img/logo.svg\" alt=\"\" width=\"128\" height=\"128\" /></span>");

    /// <summary>The first letters of a name, for an avatar.</summary>
    public static string Initials(string name)
        => string.Concat(name.Split([' ', '-', '_', '.', '@'], StringSplitOptions.RemoveEmptyEntries).Take(2).Select(p => char.ToUpperInvariant(p[0])));

    /// <summary>Text with the characters of HTML escaped, for the few places that build markup in C#.</summary>
    public static string Encode(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);

    /// <summary>A whole number with thousands separators (1,234,567).</summary>
    public static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>A short number for tiles: 950, 12.4k, 3.1M.</summary>
    public static string Short(long value) => value switch
    {
        >= 1_000_000_000 => (value / 1_000_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "G",
        >= 1_000_000 => (value / 1_000_000d).ToString("0.#", CultureInfo.InvariantCulture) + "M",
        >= 10_000 => (value / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        _ => value.ToString("N0", CultureInfo.InvariantCulture),
    };

    /// <summary>A cost estimate in dollars from millionths of a dollar ($0.0042, $12.30).</summary>
    public static string Dollars(long micros)
    {
        var dollars = micros / 1_000_000m;
        return dollars switch
        {
            0 => "$0",
            < 0.01m => "$" + dollars.ToString("0.####", CultureInfo.InvariantCulture),
            _ => "$" + dollars.ToString("N2", CultureInfo.InvariantCulture),
        };
    }

    /// <summary>The share of a part in percent for a meter (0 to 100, whole numbers).</summary>
    public static int Percent(long part, long whole) => whole <= 0 ? 0 : (int)Math.Clamp(Math.Round(part * 100d / whole), 0, 100);

    /// <summary>How MatDesign's registry knows MatAi (its accent is also in <c>css/matai.css</c> until the copy of the toolkit has it).</summary>
    public static class App
    {
        public const string Id = "matai";
        public const string Name = "MatAi";
        public const string Tagline = "The AI engine of the Mat family";

        /// <summary>The accent: a deep orchid (in MatDesign's registry since 2026-11-29); white text on it is 6.3:1. A unit test compares it with <c>matai.css</c>.</summary>
        public const string Accent = "#a21caf";
    }

    /// <summary>
    /// AI Chat: the chat of MatAi as an app of its own (<c>/Chat</c>), with its own icon on the home screen of MatOS (a launcher of MatAi's <c>/api</c>) and its own
    /// accent, a violet beside MatAi's orchid. A unit test compares it with <c>matai.css</c>, the icon and its manifest.
    /// </summary>
    public static class Chat
    {
        public const string Name = "AI Chat";
        public const string Path = "/Chat";
        public const string Icon = "/img/chat.svg";
        public const string Accent = "#7c3aed";
    }
}
