using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages;

/// <summary>The page for an error status (404, 403, ...), so the browser shows something friendly instead of an empty page; the status itself stays.</summary>
[AllowAnonymous]
[IgnoreAntiforgeryToken]
public class StatusCodeModel : PageModel
{
    public string Title { get; private set; } = "Something went wrong";

    public string Message { get; private set; } = "The request could not be processed.";

    public void OnGet(int? code)
        => (Title, Message) = code switch
        {
            404 => ("Not found", "This page does not exist, or the link no longer works."),
            403 => ("Access denied", "You do not have the permissions to open this page."),
            400 => ("Bad request", "The request was not understood."),
            429 => ("Too many attempts", "Please wait a minute and try again."),
            _ => ("Something went wrong", "The request could not be processed."),
        };
}
