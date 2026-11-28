using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Connections;

/// <summary>
/// The Connections area (MatDesign docs/PLATFORM.md "The Connections area"): what MatAi offers (<c>ai.openai</c>: the apps bound to it, each a client made by MatOS or
/// here by hand, with a new key and remove), what it uses (the sign-in through MatIdentity) and what it adds to a home screen. The content is MatPlatform's shared
/// <c>&lt;mat-connections /&gt;</c>, the same in every Mat app; its forms post to MatPlatform. Administrators only (the folder, and <c>ConnectionsAccess</c> in Program.cs).
/// </summary>
public class IndexModel : PageModel
{
    public void OnGet()
    {
    }
}
