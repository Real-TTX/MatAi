using System.Net;
using System.Security.Claims;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Users;
using MatPlatform;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;

namespace MatAi.Tests;

/// <summary>
/// The sign-in through MatIdentity (MatPlatform): a new person gets an account with the role of the claim, an account with the same address is linked only after
/// its own password (the proof of both identities), and the back-channel logout ends the sessions it names.
/// </summary>
[Collection(SiteCollection.Name)]
public sealed class IdentityTests : IClassFixture<IdentityFactory>
{
    private const string BackchannelPath = "/signout-backchannel";
    private readonly IdentityFactory _site;

    public IdentityTests(IdentityFactory site)
    {
        _site = site;
    }

    [Fact]
    public async Task The_sign_in_page_goes_on_to_matidentity_and_the_local_form_stays_reachable()
    {
        var browser = _site.Browser();

        var challenge = await browser.GetAsync("/Account/Login");
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        Assert.StartsWith(IdentityFactory.IdentityAuthority + "/connect/authorize", challenge.Headers.Location!.ToString());

        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Account/Login?local=1")).StatusCode);
    }

    [Fact]
    public async Task A_new_person_gets_an_account_with_the_role_of_the_claim()
    {
        var subject = AiFactory.Tag();
        var browser = new Browser(_site);

        Assert.Equal("/", await browser.SignInThroughIdentityAsync(Person(subject, subject + "@example.test", "sid-1", "admin")));

        Assert.Equal(HttpStatusCode.OK, (await browser.Client.GetAsync("/Settings")).StatusCode);
        var user = await FindBySubjectAsync(subject);
        Assert.Equal(UserRole.Admin, user.Role);
    }

    [Fact]
    public async Task An_account_with_the_same_address_is_linked_only_after_its_password()
    {
        var name = AiFactory.Tag();
        var email = name + "@example.test";
        var account = await _site.WithScopeAsync(sp => sp.GetRequiredService<UserService>().CreateAsync(name, name, email, "Link-Password-2026", UserRole.User, mustChangePassword: false));
        var browser = new Browser(_site);

        Assert.Equal("/Account/Login?local=1&link=1", await browser.SignInThroughIdentityAsync(Person("sub-" + name, email, "sid-link", "user")));
        // Not signed in, not linked yet.
        Assert.Null((await _site.WithScopeAsync(sp => sp.GetRequiredService<UserService>().FindAsync(account.Id)))!.ExternalSubject);
        Assert.Contains("connect it with MatIdentity", await browser.Client.GetStringAsync("/Account/Login?local=1&link=1"), StringComparison.Ordinal);

        var response = await AiFactory.PostFormAsync(browser.Client, "/Account/Login?local=1&link=1", new Dictionary<string, string> { ["Input.Username"] = email, ["Input.Password"] = "Link-Password-2026" });
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("sub-" + name, (await _site.WithScopeAsync(sp => sp.GetRequiredService<UserService>().FindAsync(account.Id)))!.ExternalSubject);
        var session = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().UserSessions.AsNoTracking().OrderByDescending(s => s.Id).FirstAsync(s => s.UserId == account.Id));
        Assert.Equal("sid-link", session.IdentitySessionId);
    }

    [Fact]
    public async Task A_back_channel_logout_ends_the_session_it_names_and_the_next_request_is_signed_out()
    {
        var subject = AiFactory.Tag();
        var first = new Browser(_site);
        var second = new Browser(_site);
        await first.SignInThroughIdentityAsync(Person(subject, subject + "@example.test", "sid-a", "user"));
        await second.SignInThroughIdentityAsync(Person(subject, subject + "@example.test", "sid-b", "user"));
        Assert.Equal(HttpStatusCode.OK, (await first.Client.GetAsync("/Chat")).StatusCode);

        var response = await _site.Engine(null).PostAsync(BackchannelPath, new FormUrlEncodedContent(new Dictionary<string, string> { ["logout_token"] = Token(subject, "sid-a") }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertSignedOut(await first.Client.GetAsync("/Chat"));
        Assert.Equal(HttpStatusCode.OK, (await second.Client.GetAsync("/Chat")).StatusCode);

        // The subject alone: every session of the person.
        Assert.Equal(HttpStatusCode.OK, (await _site.Engine(null).PostAsync(BackchannelPath, new FormUrlEncodedContent(new Dictionary<string, string> { ["logout_token"] = Token(subject, null) }))).StatusCode);
        AssertSignedOut(await second.Client.GetAsync("/Chat"));
    }

    [Fact]
    public async Task A_forged_logout_token_is_400_and_ends_nothing()
    {
        var subject = AiFactory.Tag();
        var browser = new Browser(_site);
        await browser.SignInThroughIdentityAsync(Person(subject, subject + "@example.test", "sid-x", "user"));
        var forger = new SigningCredentials(new RsaSecurityKey(System.Security.Cryptography.RSA.Create(2048)) { KeyId = "test-key" }, SecurityAlgorithms.RsaSha256);

        var response = await _site.Engine(null).PostAsync(BackchannelPath, new FormUrlEncodedContent(new Dictionary<string, string> { ["logout_token"] = Token(subject, "sid-x", forger) }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.Client.GetAsync("/Chat")).StatusCode);
    }

    [Fact]
    public async Task The_widget_of_the_last_chats_shows_a_persons_own_chats_to_that_persons_token_only()
    {
        var subject = AiFactory.Tag();
        var browser = new Browser(_site);
        await browser.SignInThroughIdentityAsync(Person(subject, subject + "@example.test", "sid-w", "user"));
        var user = await FindBySubjectAsync(subject);
        var chat = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAi.Core.Chat.ConversationService>().CreateAsync(user.Id, "default", "What did I ask last week?"));

        using var asPerson = new HttpRequestMessage(HttpMethod.Get, "/api/widgets/recentChats");
        asPerson.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", AccessToken(subject, "matos"));
        var rows = System.Text.Json.Nodes.JsonNode.Parse(await (await _site.Engine(null).SendAsync(asPerson)).Content.ReadAsStringAsync())!["items"]!.AsArray();

        var row = Assert.Single(rows)!;
        Assert.Equal(("What did I ask last week?", $"/Chat?c={chat.Id}"), ((string?)row["title"], (string?)row["url"]));

        // A machine (a client's token for itself) and another person see none of them.
        foreach (var (sub, client) in new[] { ("matos", "matos"), (AiFactory.Tag(), "matos") })
        {
            using var other = new HttpRequestMessage(HttpMethod.Get, "/api/widgets/recentChats");
            other.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", AccessToken(sub, client));
            var answer = await _site.Engine(null).SendAsync(other);
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.Empty(System.Text.Json.Nodes.JsonNode.Parse(await answer.Content.ReadAsStringAsync())!["items"]!.AsArray());
        }
    }

    /// <summary>An access token of MatIdentity for MatAi: of a person (<paramref name="subject"/> is not the client) or of a client for itself.</summary>
    private static string AccessToken(string subject, string client)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object>
            {
                ["iss"] = IdentityFactory.IdentityAuthority, ["aud"] = "matai", ["sub"] = subject, ["client_id"] = client, ["iat"] = now, ["nbf"] = now, ["exp"] = now + 300,
            },
            SigningCredentials = AiFactory.IdentityKey,
        });
    }

    private static void AssertSignedOut(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/Account/Login", response.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    private static MatIdentityPerson Person(string subject, string email, string sessionId, string role)
        => new(subject, email, subject, null, role, subject + ".id.token", new ClaimsPrincipal()) { SessionId = sessionId, EmailVerified = true };

    private Task<User> FindBySubjectAsync(string subject)
        => _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().Users.AsNoTracking().SingleAsync(u => u.ExternalSubject == subject));

    /// <summary>A logout token as MatIdentity writes it (<c>typ</c> <c>logout+jwt</c>, signed with the factory's key).</summary>
    private static string Token(string? subject, string? sessionId, SigningCredentials? credentials = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var claims = new Dictionary<string, object>
        {
            ["iss"] = IdentityFactory.IdentityAuthority,
            ["aud"] = "matai",
            ["iat"] = now,
            ["nbf"] = now,
            ["exp"] = now + 120,
            ["jti"] = Guid.NewGuid().ToString("N"),
            ["events"] = new Dictionary<string, object> { [MatIdentityLogoutToken.EventType] = new Dictionary<string, object>() },
        };
        if (subject is not null)
        {
            claims["sub"] = subject;
        }

        if (sessionId is not null)
        {
            claims["sid"] = sessionId;
        }

        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Claims = claims,
            TokenType = MatIdentityLogoutToken.TokenType,
            SigningCredentials = credentials ?? AiFactory.IdentityKey,
        });
    }

    /// <summary>A browser with its own cookies; the callback of MatIdentity runs in the app's services and its cookies are handed over.</summary>
    private sealed class Browser
    {
        private static readonly Uri Base = new("http://localhost");
        private readonly IdentityFactory _site;
        private readonly System.Net.CookieContainer _cookies = new();

        public Browser(IdentityFactory site)
        {
            _site = site;
            Client = site.CreateDefaultClient(Base, new CookieHandler(_cookies));
        }

        public HttpClient Client { get; }

        /// <summary>What <c>/signin-oidc</c> does after MatIdentity signed the person in; the cookies it sets go into this browser.</summary>
        public async Task<string> SignInThroughIdentityAsync(MatIdentityPerson person)
        {
            using var scope = _site.Services.CreateScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            http.Request.Scheme = "http";
            http.Request.Host = new HostString("localhost");
            var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
            accessor.HttpContext = http;
            try
            {
                var target = await MatIdentitySignIn.CompleteSignInAsync(http, person);
                foreach (var cookie in SetCookieHeaderValue.ParseList(http.Response.Headers.SetCookie.Select(x => x ?? string.Empty).ToList()))
                {
                    _cookies.Add(Base, new System.Net.Cookie(cookie.Name.Value!, cookie.Value.Value, "/"));
                }

                return target;
            }
            finally
            {
                accessor.HttpContext = null;
            }
        }
    }

    /// <summary>Keeps the cookies of a browser and follows no redirect.</summary>
    private sealed class CookieHandler : DelegatingHandler
    {
        private readonly System.Net.CookieContainer _cookies;

        public CookieHandler(System.Net.CookieContainer cookies)
        {
            _cookies = cookies;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var header = _cookies.GetCookieHeader(request.RequestUri!);
            if (!string.IsNullOrEmpty(header))
            {
                request.Headers.Add("Cookie", header);
            }

            var response = await base.SendAsync(request, cancellationToken);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var value in values)
                {
                    _cookies.SetCookies(request.RequestUri!, value);
                }
            }

            return response;
        }
    }
}
