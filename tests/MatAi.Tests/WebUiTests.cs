using MatAi.Core.Entities;
using MatAi.Web.Support;
using System.Text.RegularExpressions;

namespace MatAi.Tests;

/// <summary>
/// What the rules of MatDesign say about the pages of MatAi, checked on the source: they are built from the toolkit (<c>wwwroot/matui</c>), name only icons that
/// exist in its sprite, carry no inline style, script or handler, the stylesheet uses tokens only (its accent is the one exception), the scripts never turn text
/// into HTML, and the web layer does not touch the database.
/// </summary>
public partial class WebUiTests
{
    public static readonly string Web = Path.Combine(Root(), "src", "MatAi.Web");

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MatAi.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("MatAi.slnx was not found above " + AppContext.BaseDirectory);
    }

    private static IEnumerable<string> Pages() => Directory.EnumerateFiles(Path.Combine(Web, "Pages"), "*.cshtml", SearchOption.AllDirectories);

    private static IEnumerable<string> Code() => Directory.EnumerateFiles(Web, "*.cs", SearchOption.AllDirectories)
        .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Web, .. parts]));

    private static HashSet<string> Sprite() => SymbolRegex().Matches(Read("wwwroot", "matui", "matui-icons.svg")).Select(m => m.Groups[1].Value).ToHashSet();

    [GeneratedRegex(@"<symbol id=""mat-i-([a-z0-9-]+)""")]
    private static partial Regex SymbolRegex();

    [GeneratedRegex(@"<icon\b[^>]*?\bname=""([^""]+)""")]
    private static partial Regex IconTagRegex();

    [GeneratedRegex(@"""([a-z][a-z0-9-]*)""")]
    private static partial Regex QuotedWordRegex();

    [GeneratedRegex(@"\bUi\.Icon\(""([a-z0-9-]+)""")]
    private static partial Regex UiIconRegex();

    [GeneratedRegex(@"\bIcon = ""([a-z0-9-]+)""")]
    private static partial Regex IconPropertyRegex();

    [GeneratedRegex(@"new\(""[^""]+"", ""[^""]*"", ""([a-z0-9-]+)""")]
    private static partial Regex NavItemIconRegex();

    [GeneratedRegex(@"<(?:form|button)\b[^>]*\basp-page-handler=""[^""]+""[^>]*>")]
    private static partial Regex HandlerTagRegex();

    [Fact]
    public void The_toolkit_is_in_the_static_files_and_says_which_version_it_is()
    {
        foreach (var file in new[] { "matui.css", "matui.js", "matui.boot.js", "matui-icons.svg" })
        {
            Assert.True(File.Exists(Path.Combine(Web, "wwwroot", "matui", file)), file + " is missing; scripts/update-matui.ps1 brings it");
        }

        Assert.Matches(@"^/\* MatUi \S+ \(", File.ReadLines(Path.Combine(Web, "wwwroot", "matui", "matui.css")).First());
    }

    [Fact]
    public void The_accent_is_the_same_in_the_code_the_stylesheet_the_logo_and_the_manifest()
    {
        // MatAi is not in MatDesign's registry yet: its stylesheet sets the accent (IDENT-01), the logo's tile is it (IDENT-03).
        var inCode = Regex.Match(Read("Support", "Ui.cs"), @"Accent = ""(#[0-9a-f]{6})""").Groups[1].Value;
        var inCss = Regex.Match(Read("wwwroot", "css", "matai.css"), @"\[data-app=""matai""\]\s*\{\s*--mat-app-accent:\s*(#[0-9a-f]{6})").Groups[1].Value;
        Assert.Equal("#a21caf", inCode);
        Assert.Equal(inCode, inCss);
        Assert.Contains($"main colour {inCode}", Read("wwwroot", "img", "logo.svg"), StringComparison.OrdinalIgnoreCase);   // the icon system draws the tile from the accent (Matthix.Apps docs/ICONS.md)
        Assert.Contains($"\"theme_color\": \"{inCode}\"", Read("wwwroot", "manifest.webmanifest"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_launcher_of_AI_Chat_keeps_its_icon_and_the_chat_page_has_no_look_of_its_own()
    {
        // AI Chat's launcher on MatOS's home screen keeps its tile in violet; the page itself is MatAi's (MatUi's shell, MatAi's accent, MatAi's manifest).
        var inCode = Regex.Match(Read("Support", "Ui.cs"), @"class Chat\b[\s\S]*?Accent = ""(#[0-9a-f]{6})""").Groups[1].Value;
        Assert.Equal("#7c3aed", inCode);
        Assert.Contains($"<rect width=\"128\" height=\"128\" rx=\"28\" fill=\"{inCode}\"/>", Read("wwwroot", "img", "chat.svg"), StringComparison.Ordinal);
        Assert.DoesNotContain("data-ai-view", Read("wwwroot", "css", "matai.css"), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(Web, "wwwroot", "chat.webmanifest")));
    }

    [Theory]
    [InlineData("#a21caf")]
    [InlineData("#7c3aed")]
    public void The_accent_carries_white_text_and_the_dark_text_of_the_dark_theme(string hex)
    {
        // IDENT-02: white on the accent reaches AA (4.5:1); dark mode mixes 74 % of it with white and writes #0b1020 on it. MatAi's orchid and AI Chat's violet.
        var accent = Rgb(hex);
        Assert.True(Contrast(Luminance(accent), 1.0) >= 4.5);
        var dark = Mix(accent, (1, 1, 1), 0.74);
        Assert.True(Contrast(Luminance(dark), Luminance(Rgb("#0b1020"))) >= 4.5);
    }

    [Fact]
    public void Every_icon_the_pages_name_is_in_the_sprite()
    {
        var sprite = Sprite();
        var missing = new List<string>();
        foreach (var file in Pages().Concat(Code()))
        {
            var text = File.ReadAllText(file);
            var names = new List<string>();
            foreach (Match tag in IconTagRegex().Matches(text))
            {
                var value = tag.Groups[1].Value;
                names.AddRange(value.StartsWith('@') ? QuotedWordRegex().Matches(value).Select(m => m.Groups[1].Value) : [value]);
            }

            names.AddRange(UiIconRegex().Matches(text).Select(m => m.Groups[1].Value));
            names.AddRange(IconPropertyRegex().Matches(text).Select(m => m.Groups[1].Value));
            if (file.EndsWith("Navigation.cs", StringComparison.Ordinal))
            {
                names.AddRange(NavItemIconRegex().Matches(text).Select(m => m.Groups[1].Value));
            }

            missing.AddRange(names.Where(n => !sprite.Contains(n)).Select(n => $"{Path.GetRelativePath(Web, file)}: {n}"));
        }

        Assert.Empty(missing);
        // The script draws icons too.
        foreach (Match m in Regex.Matches(Read("wwwroot", "js", "matai.js"), @"(?:icon|iconButton)\('([a-z0-9-]+)'"))
        {
            Assert.Contains(m.Groups[1].Value, sprite);
        }
    }

    [Fact]
    public void The_icons_of_tool_calls_and_of_files_are_in_the_sprite()
    {
        // These are chosen in code: the check of the pages does not see their names.
        var sprite = Sprite();
        foreach (var file in new[] { "RunView.cs", "FileView.cs" })
        {
            var names = Regex.Matches(Read("Support", file), @"=> ""([a-z-]+)""|\? ""([a-z-]+)""|: ""([a-z-]+)""").Select(m => m.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value)
                .Where(n => !n.StartsWith("mat-pill", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(names);
            Assert.DoesNotContain(names, n => !sprite.Contains(n));
        }
    }

    [Theory]
    [InlineData("Report.PDF", ChatFileKind.Pdf, "file-text", "PDF, 2 KB")]
    [InlineData("contacts.csv", ChatFileKind.Text, "table", "CSV, 2 KB")]
    [InlineData("photo.jpg", ChatFileKind.Image, "image", "JPG, 2 KB")]
    [InlineData("data.something", ChatFileKind.Other, "file", "2 KB")]
    public void A_file_has_the_icon_of_its_type_and_says_its_size(string name, ChatFileKind kind, string icon, string meta)
    {
        var file = new ChatFile { Name = name, Kind = kind, Size = 2048 };
        Assert.Equal(icon, FileView.Icon(file));
        Assert.Equal(meta, FileView.Meta(file));
    }

    [Theory]
    [InlineData(1600, 1000, 320, 200)]
    [InlineData(1200, 1600, 216, 288)]
    [InlineData(40, 20, 40, 20)]
    public void A_picture_alone_has_a_size_that_fits_and_keeps_its_shape(int width, int height, int shownWidth, int shownHeight)
        => Assert.Equal((shownWidth, shownHeight), FileView.Shown(new ChatFile { Width = width, Height = height }));

    [Fact]
    public void The_pages_find_their_icons_by_name_at_all()
    {
        var count = Pages().Sum(f => IconTagRegex().Matches(File.ReadAllText(f)).Count);
        Assert.True(count > 60, $"found only {count} icons in the pages");
    }

    [Fact]
    public void A_page_has_no_inline_style_no_inline_script_and_no_event_handler()
    {
        var problems = new List<string>();
        foreach (var file in Pages())
        {
            var text = File.ReadAllText(file);
            if (Regex.IsMatch(text, @"<[a-z][^>]*\sstyle="""))
            {
                problems.Add(Path.GetRelativePath(Web, file) + ": style attribute");
            }

            if (Regex.IsMatch(text, @"<[a-z][^>]*\son[a-z]+="""))
            {
                problems.Add(Path.GetRelativePath(Web, file) + ": event handler attribute");
            }

            if (Regex.IsMatch(text, @"<script(?![^>]*\ssrc=)[^>]*>"))
            {
                problems.Add(Path.GetRelativePath(Web, file) + ": inline script");
            }
        }

        Assert.Empty(problems);
    }

    [Fact]
    public void A_page_loads_nothing_from_another_site()
    {
        Assert.Empty(Pages().Where(f => Regex.IsMatch(File.ReadAllText(f), @"(src|href)=""https?://")).Select(f => Path.GetRelativePath(Web, f)));
    }

    [Fact]
    public void The_stylesheet_of_the_app_uses_tokens_and_no_literal_colours_except_its_accent()
    {
        var css = Regex.Replace(Read("wwwroot", "css", "matai.css"), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        // The two accents: MatAi's and AI Chat's.
        css = Regex.Replace(css, @"\[data-(app=""matai""|ai-view=""chat"")\]\s*\{[^}]*\}", string.Empty);
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|\brgba?\(|\bhsla?\(", css);
    }

    [Fact]
    public void The_classes_of_the_app_start_with_ai()
    {
        // CODE-04: the toolkit's classes start with mat-, the app's own ones with its own prefix.
        var css = Regex.Replace(Read("wwwroot", "css", "matai.css"), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var selectors = Regex.Matches(css, @"(?<![\w-])\.([a-z][a-z0-9_-]*)").Select(m => m.Groups[1].Value).Distinct();
        Assert.All(selectors, c => Assert.True(c.StartsWith("ai-") || c.StartsWith("mat-") || c is "is-active" or "is-done" or "is-error",
            $".{c} is neither of the app nor of the toolkit"));
    }

    [Fact]
    public void The_scripts_never_turn_text_into_html()
    {
        // The Markdown of an answer becomes elements with text in them: whatever a model writes, it is never markup.
        foreach (var file in new[] { Path.Combine("wwwroot", "js", "matai.js"), Path.Combine("wwwroot", "widget.js") })
        {
            var js = Read(file);
            Assert.DoesNotMatch(@"\.innerHTML\b|\.outerHTML\b|insertAdjacentHTML|document\.write|\beval\(|new Function\(", js);
        }
    }

    [Fact]
    public void A_link_of_the_markdown_is_only_http_https_or_mailto()
    {
        var js = Read("wwwroot", "js", "matai.js");
        Assert.Contains(@"/^(https?:\/\/|mailto:)/i.test(url)", js, StringComparison.Ordinal);
    }

    [Fact]
    public void The_web_layer_does_not_touch_the_database()
    {
        // The rule of the family: models and the business layer in Core, no SQL and no DbContext in the frontend (only Program.cs registers it).
        var problems = Code().Concat(Pages())
            .Where(f => Path.GetFileName(f) != "Program.cs")
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"\bMatAiDbContext\b|\bMicrosoft\.EntityFrameworkCore\b|\bDatabase\.(Migrate|ExecuteSql|BeginTransaction)"))
            .Select(f => Path.GetRelativePath(Web, f))
            .ToList();
        Assert.Empty(problems);
    }

    [Fact]
    public void Every_form_of_the_toolkit_is_novalidate()
    {
        var problems = new List<string>();
        foreach (var file in Pages())
        {
            foreach (Match form in Regex.Matches(File.ReadAllText(file), @"<form\b[^>]*\bclass=""[^""]*\bmat-form\b[^""]*""[^>]*>"))
            {
                if (!form.Value.Contains("novalidate", StringComparison.Ordinal))
                {
                    problems.Add(Path.GetRelativePath(Web, file) + ": a mat-form without novalidate");
                }
            }
        }

        Assert.Empty(problems);
    }

    [Fact]
    public void A_handler_of_a_page_that_reads_its_id_from_the_address_keeps_the_id()
    {
        // asp-page-handler writes an address of its own (?handler=X) and drops the query of the page: without asp-route-id the post arrives without the id.
        var problems = new List<string>();
        foreach (var page in Pages())
        {
            var model = page + ".cs";
            if (!File.Exists(model) || !File.ReadAllText(model).Contains("SupportsGet = true, Name = \"id\"", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (Match tag in HandlerTagRegex().Matches(File.ReadAllText(page)))
            {
                if (!tag.Value.Contains("asp-route-id=", StringComparison.Ordinal))
                {
                    problems.Add($"{Path.GetFileName(page)}: {tag.Value[..Math.Min(tag.Value.Length, 80)]}");
                }
            }
        }

        Assert.Empty(problems);
    }

    private static (double R, double G, double B) Rgb(string hex)
        => (Convert.ToInt32(hex[1..3], 16) / 255d, Convert.ToInt32(hex[3..5], 16) / 255d, Convert.ToInt32(hex[5..7], 16) / 255d);

    private static double Linear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    private static double Luminance((double R, double G, double B) c) => 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);

    private static double Contrast(double a, double b) => (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);

    /// <summary>color-mix in OKLab, as the toolkit derives the accent of the dark theme.</summary>
    private static (double R, double G, double B) Mix((double R, double G, double B) a, (double R, double G, double B) b, double share)
    {
        var x = OkLab(a);
        var y = OkLab(b);
        return FromOkLab((x.L * share + y.L * (1 - share), x.A * share + y.A * (1 - share), x.B * share + y.B * (1 - share)));
    }

    private static (double L, double A, double B) OkLab((double R, double G, double B) c)
    {
        var (r, g, b) = (Linear(c.R), Linear(c.G), Linear(c.B));
        var l = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b);
        var m = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b);
        var s = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b);
        return (0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s, 1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s, 0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s);
    }

    private static (double R, double G, double B) FromOkLab((double L, double A, double B) c)
    {
        var l = Math.Pow(c.L + 0.3963377774 * c.A + 0.2158037573 * c.B, 3);
        var m = Math.Pow(c.L - 0.1055613458 * c.A - 0.0638541728 * c.B, 3);
        var s = Math.Pow(c.L - 0.0894841775 * c.A - 1.2914855480 * c.B, 3);
        double Gamma(double v) => Math.Clamp(v <= 0.0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055, 0, 1);
        return (Gamma(4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s), Gamma(-1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s), Gamma(-0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s));
    }
}
