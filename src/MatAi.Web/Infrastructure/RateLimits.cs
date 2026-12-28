using System.Threading.RateLimiting;

namespace MatAi.Web.Infrastructure;

/// <summary>
/// Limits per client address, so nobody can try passwords, codes or keys by the thousand: the sign-in pages (POSTs only), the engine API, the anonymous platform
/// endpoints, the key check of the OpenAI-compatible API (only answers 401 count) and the public assistants (a coarse limit in front of their own per-visitor limits) and the uploads of the chat.
/// Behind a proxy the address is the one the proxy saw (forwarded headers from known proxies only). The numbers per minute can be changed
/// (<c>MatAi__RateLimits__SignIn</c>, <c>__Api</c>, <c>__Public</c>, <c>__Upload</c>); the tests raise them, because all their requests come from one address.
/// </summary>
public static class RateLimits
{
    public const string SignIn = "sign-in";
    public const string Api = "api";
    public const string Public = "public";
    public const string Upload = "upload";

    public static IServiceCollection AddMatAiRateLimits(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("MatAi:RateLimits");
        var signIn = section.GetValue("SignIn", 20);
        var api = section.GetValue("Api", 240);
        var upload = section.GetValue("Upload", 120);
        var open = section.GetValue("Public", 120);
        return services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(SignIn, http => HttpMethods.IsGet(http.Request.Method) ? RateLimitPartition.GetNoLimiter("get") : PerAddress(http, signIn));
            options.AddPolicy(Api, http => PerAddress(http, api));
            options.AddPolicy(Upload, http => PerAddress(http, upload));
            options.AddPolicy(Public, http => PerAddress(http, open));
        });
    }

    private static RateLimitPartition<string> PerAddress(HttpContext http, int perMinute)
        => RateLimitPartition.GetFixedWindowLimiter(
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
}
