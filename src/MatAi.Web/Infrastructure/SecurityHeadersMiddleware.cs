using MatAi.Core.Assistants;

namespace MatAi.Web.Infrastructure;

/// <summary>
/// The security headers of every answer: no sniffing, no referrer, a content security policy that allows only MatAi's own files (no inline script or style,
/// the pages have none). Pages may be framed only by MatAi itself, except the embedded page of a public assistant (<c>/a/{slug}?embed=1</c>): the sites of
/// its allowed origins may frame it (<c>frame-ancestors</c>), every other site may not. The files of the chat (<c>/chat/files</c>) get a policy that allows nothing.
/// </summary>
public sealed class SecurityHeadersMiddleware
{
    private const string Policy = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; font-src 'self'; connect-src 'self'; "
                                  + "manifest-src 'self'; worker-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'";

    /// <summary>What a person or a tool brought is shown without any right: no script, no style, nothing loaded, an origin of its own.</summary>
    private const string FilePolicy = "sandbox; default-src 'none'";

    private readonly RequestDelegate _next;

    public SecurityHeadersMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, AssistantService assistants)
    {
        var ancestors = "'self'";
        var path = context.Request.Path;
        var embedded = path.StartsWithSegments("/a", out var rest) && rest.HasValue && rest.Value!.Count(c => c == '/') == 1 && context.Request.Query["embed"] == "1";
        if (embedded && AssistantService.IsValidSlug(rest.Value![1..]) && await assistants.FindBySlugAsync(rest.Value![1..], context.RequestAborted) is { } assistant)
        {
            ancestors = string.Join(' ', assistant.Origins.Prepend("'self'"));
        }

        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers["X-Content-Type-Options"] = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
            headers["Content-Security-Policy"] = (path.StartsWithSegments("/chat/files") ? FilePolicy : Policy) + "; frame-ancestors " + ancestors;
            if (!embedded)
            {
                headers["X-Frame-Options"] = "SAMEORIGIN";
            }

            return Task.CompletedTask;
        });

        await _next(context);
    }
}
