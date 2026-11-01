using MatAi.Core.Assistants;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Web.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Public;

/// <summary>
/// The page of a public assistant (<c>/a/{slug}</c>), for visitors without an account; with <c>?embed=1</c> the compact form inside the widget's frame. The
/// conversation lives in the visitor's browser tab (sessionStorage) and goes to <c>/a/{slug}/api/chat</c> with each question.
/// </summary>
[AllowAnonymous]
public class AssistantModel : PageModel
{
    private readonly AssistantService _assistants;
    private readonly SystemConfigService _config;

    public AssistantModel(AssistantService assistants, SystemConfigService config)
    {
        _assistants = assistants;
        _config = config;
    }

    public Assistant? Assistant { get; private set; }

    public bool Embedded { get; private set; }

    public async Task<IActionResult> OnGetAsync(string slug)
    {
        Embedded = Request.Query["embed"] == "1";
        Assistant = await AssistantEndpoints.AvailableAsync(slug, _assistants, _config, HttpContext.RequestAborted);
        if (Assistant is null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
        }
        else
        {
            // The visitor's random id: the limits per visitor count it next to the address.
            AssistantEndpoints.VisitorId(HttpContext);
        }

        return Page();
    }
}
