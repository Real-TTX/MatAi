using MatAi.Core.Configuration;
using MatAi.Core.Users;
using MatPlatform;

namespace MatAi.Web.Infrastructure;

/// <summary>Whether the first-run setup is done: a user exists, or the setup was marked done (the engine API, <c>MATAI_ADMIN_PASSWORD</c>). Cached once true.</summary>
public sealed class SetupState
{
    private volatile bool _done;

    public async Task<bool> IsDoneAsync(IServiceProvider services, CancellationToken ct)
    {
        if (_done)
        {
            return true;
        }

        var done = (await services.GetRequiredService<SystemConfigService>().GetAsync(ct)).SetupCompleted
                   || await services.GetRequiredService<UserService>().CountAsync(ct) > 0;
        _done = done;
        return done;
    }

    /// <summary>The engine API turned it off again: ask the next time.</summary>
    public void Reset() => _done = false;
}

/// <summary>The addresses the guards leave alone: files, the APIs, the public assistants and the callbacks of MatIdentity.</summary>
public static class OpenPaths
{
    private static readonly string[] Static = ["/css", "/js", "/img", "/matui", "/manifest.webmanifest", "/favicon.ico", "/widget.js"];

    public static bool IsOpen(PathString path)
        => Static.Any(p => path.StartsWithSegments(p))
           || path.StartsWithSegments("/api")
           || path.StartsWithSegments("/v1")
           || path.StartsWithSegments("/a")
           || path.StartsWithSegments(MatIdentitySignIn.CallbackPath)
           || path.StartsWithSegments(MatIdentitySignIn.SignedOutCallbackPath)
           || path.StartsWithSegments(MatIdentitySignIn.BackchannelLogoutPath);
}

/// <summary>On a fresh install (no user, setup not done) every page goes to the first-run setup (<c>/Setup</c>), which creates the first administrator.</summary>
public sealed class SetupGuardMiddleware
{
    private readonly RequestDelegate _next;
    private readonly SetupState _state;

    public SetupGuardMiddleware(RequestDelegate next, SetupState state)
    {
        _next = next;
        _state = state;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path;
        if (!path.StartsWithSegments("/Setup") && !OpenPaths.IsOpen(path) && !path.StartsWithSegments("/StatusCode")
            && !await _state.IsDoneAsync(context.RequestServices, context.RequestAborted))
        {
            context.Response.Redirect("/Setup");
            return;
        }

        await _next(context);
    }
}

/// <summary>While a person must change the password, every page goes to the password tab of the account (account pages, sign-out and files stay open).</summary>
public sealed class PasswordChangeGuardMiddleware
{
    private readonly RequestDelegate _next;

    public PasswordChangeGuardMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path;
        if (context.User.Identity?.IsAuthenticated == true && context.User.MustChangePassword()
            && !path.StartsWithSegments("/Account") && !OpenPaths.IsOpen(path))
        {
            context.Response.Redirect("/Account/Profile?tab=password");
            return;
        }

        await _next(context);
    }
}
