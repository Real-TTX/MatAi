using System.Net;
using System.Text.Json.Nodes;
using MatAi.Core.Providers.ChatGpt;
using MatAi.Web.Pages.Profiles;

namespace MatAi.Tests;

/// <summary>A clock the test moves.</summary>
public sealed class ManualTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>A token store in memory: what the account would write into the encrypted column.</summary>
public sealed class MemoryTokenStore : IChatGptTokenStore
{
    public string? Json { get; set; }

    public int Saves { get; private set; }

    public Task<string?> LoadAsync(CancellationToken ct) => Task.FromResult(Json);

    public Task SaveAsync(string? json, CancellationToken ct)
    {
        Json = json;
        Saves++;
        return Task.CompletedTask;
    }
}

/// <summary>
/// The state machine of the ChatGPT sign-in and the handling of its tokens, against <see cref="FakeChatGpt"/> (HTTP mocked, a clock the test moves): the code,
/// the polling at most once per interval, the exchange, the expiry of a code, the renewal shortly before the token expires, rotation, a refused or reused refresh
/// token that makes the sign-in dead, passing failures that do not, one renewal for many callers, the worker's renewal, and that no token reaches a status or a
/// log line.
/// </summary>
public sealed class ChatGptAccountTests
{
    private readonly ManualTime _time = new();
    private readonly FakeChatGpt _fake;
    private readonly MemoryTokenStore _store = new();
    private readonly ChatGptLoginState _state = new();
    private readonly List<string> _log = [];

    public ChatGptAccountTests()
    {
        _fake = new FakeChatGpt(() => _time.Now);
    }

    private ChatGptAccount Account() => new(_store, () => new HttpClient(_fake, disposeHandler: false),
        new ChatGptEndpoints(FakeChatGpt.Issuer, FakeChatGpt.Backend, 3), _state, _time, "Profiles → ChatGPT", m => _log.Add(m));

    private async Task<ChatGptAccount> ConnectedAsync()
    {
        var account = Account();
        var (pending, _) = await account.StartLoginAsync();
        _fake.Approve(pending!.UserCode);
        _time.Advance(TimeSpan.FromSeconds(3));
        Assert.True((await account.GetStatusAsync(poll: true)).Connected);
        return account;
    }

    private JsonObject Stored() => (JsonObject)JsonNode.Parse(_store.Json!)!;

    [Fact]
    public async Task The_sign_in_shows_a_code_asks_at_most_once_per_interval_and_stores_the_tokens_once_confirmed()
    {
        var account = Account();
        var (pending, error) = await account.StartLoginAsync();

        Assert.Null(error);
        Assert.Matches("^ABCD-\\d{4}$", pending!.UserCode);
        Assert.Equal(FakeChatGpt.Issuer + "/codex/device", pending.VerificationUrl);
        Assert.Equal(3, pending.IntervalSeconds); // the fake says 1, the floor is 3
        Assert.Equal("app_EMoamEEZ73f0CkXaXp7hrann", (string?)Assert.Single(_fake.To("/usercode")).Body!["client_id"]);

        // Asked again and again before the interval passed: OpenAI is not asked.
        for (var i = 0; i < 5; i++)
        {
            Assert.False((await account.GetStatusAsync(poll: true)).Connected);
        }

        Assert.Empty(_fake.To("/deviceauth/token"));

        // Not confirmed yet: 403, still waiting.
        _time.Advance(TimeSpan.FromSeconds(3));
        var waiting = await account.GetStatusAsync(poll: true);
        Assert.NotNull(waiting.Pending);
        Assert.Null(waiting.LoginError);
        Assert.Single(_fake.To("/deviceauth/token"));

        // Confirmed: the code is exchanged, the tokens stored.
        _fake.Approve(pending.UserCode);
        _time.Advance(TimeSpan.FromSeconds(3));
        var status = await account.GetStatusAsync(poll: true);

        Assert.True(status.Connected);
        Assert.Null(status.Pending);
        Assert.Equal(("person@example.test", "plus"), (status.Email, status.Plan));
        Assert.Equal(_time.Now.UtcDateTime.AddHours(1), status.AccessExpiresAt!.Value, TimeSpan.FromSeconds(1));
        var exchange = Assert.Single(_fake.To("/oauth/token"));
        Assert.Equal(("authorization_code", FakeChatGpt.Issuer + "/deviceauth/callback"), ((string?)exchange.Body!["grant_type"], (string?)exchange.Body["redirect_uri"]));
        Assert.All(_fake.Requests, r => Assert.StartsWith("MatAi/", r.Headers["user-agent"]));

        var stored = Stored();
        Assert.StartsWith("rt-secret-", (string?)stored["RefreshToken"]);
        Assert.Equal("acct-123", (string?)stored["AccountId"]);
    }

    [Fact]
    public async Task Neither_the_status_nor_the_json_of_the_page_nor_a_log_line_carries_a_token()
    {
        var account = await ConnectedAsync();
        _time.Advance(TimeSpan.FromMinutes(59)); // within the skew: renewed
        await account.GetAccessTokenAsync();

        var stored = Stored();
        var secrets = new[] { (string)stored["AccessToken"]!, (string)stored["RefreshToken"]!, (string)stored["IdToken"]! };
        var status = await account.GetStatusAsync(poll: false);
        var shown = FakeChatGpt.Serialize(EditModel.StatusJson(status)) + status + string.Join("\n", _log);

        Assert.All(secrets, s => Assert.DoesNotContain(s, shown));
        Assert.DoesNotContain("rt-secret", shown);
        Assert.Contains(_log, l => l.Contains("connected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_code_expires_after_fifteen_minutes_and_a_refused_start_or_exchange_says_why()
    {
        var account = Account();
        await account.StartLoginAsync();
        _time.Advance(TimeSpan.FromMinutes(15));
        var expired = await account.GetStatusAsync(poll: true);
        Assert.Null(expired.Pending);
        Assert.Equal("The code expired. Start the sign-in again.", expired.LoginError);

        _fake.UserCodeStatus = HttpStatusCode.TooManyRequests;
        var (pending, error) = await account.StartLoginAsync();
        Assert.Null(pending);
        Assert.Contains("too many", error);

        _fake.UserCodeStatus = HttpStatusCode.NotFound;
        Assert.Contains("does not offer the device sign-in", (await account.StartLoginAsync()).Error);

        _fake.UserCodeStatus = null;
        var cancelled = Account();
        await cancelled.StartLoginAsync();
        cancelled.CancelLogin();
        Assert.Null((await cancelled.GetStatusAsync(poll: true)).Pending);
        Assert.Null(_store.Json);
    }

    [Fact]
    public async Task A_valid_token_is_used_as_it_is_and_one_that_expires_within_two_minutes_is_renewed_and_rotated()
    {
        var account = await ConnectedAsync();
        var first = Stored();
        var calls = _fake.To("/oauth/token").Count;

        var access = await account.GetAccessTokenAsync();
        Assert.Equal((string?)first["AccessToken"], access.Token);
        Assert.Equal("acct-123", access.AccountId);
        Assert.Equal(calls, _fake.To("/oauth/token").Count);

        _time.Advance(TimeSpan.FromMinutes(59));
        var renewed = await account.GetAccessTokenAsync();

        Assert.NotEqual((string?)first["AccessToken"], renewed.Token);
        var refresh = _fake.To("/oauth/token").Last();
        Assert.Equal(("refresh_token", (string?)first["RefreshToken"]), ((string?)refresh.Body!["grant_type"], (string?)refresh.Body["refresh_token"]));
        var now = Stored();
        Assert.NotEqual((string?)first["RefreshToken"], (string?)now["RefreshToken"]);
        Assert.NotNull((await account.GetStatusAsync(poll: false)).LastRefresh);
    }

    [Fact]
    public async Task Many_callers_at_once_renew_the_token_only_once()
    {
        var account = await ConnectedAsync();
        _time.Advance(TimeSpan.FromMinutes(59));
        var before = _fake.To("/oauth/token").Count;

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Account().GetAccessTokenAsync())));

        Assert.Equal(before + 1, _fake.To("/oauth/token").Count);
        Assert.All(results, r => Assert.NotNull(r.Token));
        Assert.Single(results.Select(r => r.Token).Distinct());
    }

    [Fact]
    public async Task A_refused_refresh_token_makes_the_sign_in_dead_and_it_is_never_sent_again()
    {
        var account = await ConnectedAsync();
        _fake.RefreshStatus = HttpStatusCode.BadRequest;
        _fake.RefreshError = "invalid_grant";
        _time.Advance(TimeSpan.FromHours(2));

        var access = await account.GetAccessTokenAsync();

        Assert.Null(access.Token);
        Assert.Contains("expired or was revoked. Connect it again under Profiles → ChatGPT", access.Error);
        var status = await account.GetStatusAsync(poll: false);
        Assert.True(status.Dead);
        Assert.False(status.Connected);
        Assert.Equal(string.Empty, (string?)Stored()["RefreshToken"]);

        var calls = _fake.To("/oauth/token").Count;
        Assert.Null((await account.GetAccessTokenAsync()).Token);
        Assert.Equal(calls, _fake.To("/oauth/token").Count);
    }

    [Fact]
    public async Task A_refresh_token_another_client_used_says_so()
    {
        var account = await ConnectedAsync();
        _fake.RevokeAll(); // used up elsewhere: the next use is a reuse
        _time.Advance(TimeSpan.FromHours(2));

        var access = await account.GetAccessTokenAsync();

        Assert.Null(access.Token);
        Assert.Contains("Another client used the sign-in", access.Error);
        Assert.True((await account.GetStatusAsync(poll: false)).Dead);
    }

    [Fact]
    public async Task A_passing_failure_keeps_the_sign_in_and_a_token_that_is_still_valid_carries_the_call()
    {
        var account = await ConnectedAsync();
        _fake.RefreshStatus = HttpStatusCode.ServiceUnavailable;

        _time.Advance(TimeSpan.FromSeconds(3600 - 60)); // a minute left: within the skew, still valid
        var carried = await account.GetAccessTokenAsync();
        Assert.NotNull(carried.Token);

        _time.Advance(TimeSpan.FromMinutes(5)); // expired
        var failed = await account.GetAccessTokenAsync();
        Assert.Null(failed.Token);
        Assert.Contains("could not be renewed just now (HTTP 503)", failed.Error);
        Assert.False((await account.GetStatusAsync(poll: false)).Dead);

        _fake.RefreshStatus = null;
        Assert.NotNull((await account.GetAccessTokenAsync()).Token);
    }

    [Fact]
    public async Task The_worker_renews_a_token_in_its_last_quarter_of_an_hour_and_one_not_renewed_for_a_week()
    {
        _fake.AccessLifetime = TimeSpan.FromDays(10);
        var account = await ConnectedAsync();
        var calls = _fake.To("/oauth/token").Count;

        Assert.Null(await account.RefreshIfDueAsync());
        Assert.Equal(calls, _fake.To("/oauth/token").Count);

        _time.Advance(TimeSpan.FromDays(7));
        Assert.Null(await account.RefreshIfDueAsync());
        Assert.Equal(calls + 1, _fake.To("/oauth/token").Count);

        _time.Advance(TimeSpan.FromDays(1));
        Assert.Null(await account.RefreshIfDueAsync());
        Assert.Equal(calls + 1, _fake.To("/oauth/token").Count);

        _fake.AccessLifetime = TimeSpan.FromMinutes(10);
        await account.GetAccessTokenAsync(force: true);
        Assert.Null(await account.RefreshIfDueAsync()); // expires within a quarter of an hour: renewed again
        Assert.Equal(calls + 3, _fake.To("/oauth/token").Count);

        _fake.RefreshStatus = HttpStatusCode.Unauthorized;
        Assert.Contains("expired or was revoked", await account.RefreshIfDueAsync());
    }

    [Fact]
    public async Task The_models_of_the_account_are_listed_without_the_hidden_ones_and_disconnect_forgets_everything()
    {
        var account = await ConnectedAsync();

        var (models, error) = await account.ListModelsAsync();
        Assert.Null(error);
        Assert.Equal(["gpt-text", "gpt-tools"], models.Select(m => m.Slug));
        var asked = Assert.Single(_fake.To("/models"));
        Assert.Equal(("acct-123", "matai", "responses=experimental"), (asked.Headers["chatgpt-account-id"], asked.Headers["originator"], asked.Headers["openai-beta"]));

        await account.ListModelsAsync();
        Assert.Single(_fake.To("/models")); // kept a while

        await account.DisconnectAsync();
        Assert.Null(_store.Json);
        var status = await account.GetStatusAsync(poll: false);
        Assert.False(status.Connected);
        Assert.False(status.Dead);
        Assert.Contains("not connected", (await account.GetAccessTokenAsync()).Error);
    }

    [Fact]
    public void The_claims_of_the_tokens_give_the_expiry_the_account_and_the_plan_and_expires_in_is_the_fallback()
    {
        var t = new ChatGptAccount.TokenSet();
        var now = new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Utc);
        var plain = JsonNode.Parse("""{"access_token":"not-a-jwt","refresh_token":"r1","expires_in":600}""")!.ToJsonString();
        using (var doc = System.Text.Json.JsonDocument.Parse(plain))
        {
            Assert.True(ChatGptAccount.Apply(t, doc.RootElement, now));
        }

        Assert.Equal((now.AddSeconds(600), "r1", string.Empty), (t.ExpiresAt, t.RefreshToken, t.AccountId));

        using (var none = System.Text.Json.JsonDocument.Parse("""{"refresh_token":"r2"}"""))
        {
            Assert.False(ChatGptAccount.Apply(t, none.RootElement, now));
        }

        Assert.Equal("r1", t.RefreshToken);
        Assert.Equal("tokens", t.ToString());
    }
}
