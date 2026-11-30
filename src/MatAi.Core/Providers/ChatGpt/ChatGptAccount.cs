using System.Text;
using System.Text.Json;

namespace MatAi.Core.Providers.ChatGpt;

/// <summary>Where the sign-in of a ChatGPT account talks to. The defaults are OpenAI's; the configuration (<c>MatAi:ChatGpt:Issuer</c>, <c>:BackendBase</c>,
/// <c>:MinPollSeconds</c>) exists so a test can point MatAi at a local stand-in, it is not a setting for people.</summary>
public sealed record ChatGptEndpoints(string Issuer, string BackendBase, int MinPollSeconds)
{
    public static ChatGptEndpoints Default { get; } = new("https://auth.openai.com", "https://chatgpt.com/backend-api/codex", 3);

    public static ChatGptEndpoints From(string? issuer, string? backendBase, string? minPollSeconds) => new(
        (string.IsNullOrWhiteSpace(issuer) ? Default.Issuer : issuer.Trim()).TrimEnd('/'),
        (string.IsNullOrWhiteSpace(backendBase) ? Default.BackendBase : backendBase.Trim()).TrimEnd('/'),
        int.TryParse(minPollSeconds, out var n) && n > 0 ? n : Default.MinPollSeconds);
}

/// <summary>A device login under way: the code the person types at <see cref="VerificationUrl"/>.</summary>
public sealed class ChatGptPendingLogin
{
    public string DeviceAuthId { get; init; } = string.Empty;

    public string UserCode { get; init; } = string.Empty;

    public string VerificationUrl { get; init; } = string.Empty;

    public DateTime ExpiresAt { get; init; }

    public int IntervalSeconds { get; init; }

    public DateTime NextPollAt { get; set; }
}

/// <summary>A model the account offers (the backend's slug and its display name).</summary>
public sealed record ChatGptModel(string Slug, string Name);

/// <summary>What a page shows of an account. Never a token.</summary>
public sealed record ChatGptStatus(bool Connected, string? Email, string? Plan, DateTime? AccessExpiresAt, DateTime? ConnectedAt, DateTime? LastRefresh, string? Error,
    ChatGptPendingLogin? Pending, string? LoginError)
{
    /// <summary>A sign-in is stored but the server refused it: the person connects again.</summary>
    public bool Dead => !Connected && Error is not null;
}

/// <summary>A usable access token and the account id the backend wants in a header, or the reason there is none (a sentence for people).</summary>
public sealed record ChatGptAccess(string? Token, string? AccountId, string? Error)
{
    public override string ToString() => Error ?? "token";
}

/// <summary>What has to outlive one request for one account: the device login under way and the lock that serialises everything that talks to the token
/// endpoint (a refresh token may be used by one caller only). One per profile for the life of the process (<see cref="ChatGptAccounts"/>).</summary>
public sealed class ChatGptLoginState
{
    public SemaphoreSlim Lock { get; } = new(1, 1);

    public ChatGptPendingLogin? Pending { get; set; }

    public string? LastLoginError { get; set; }

    public int TransportErrors { get; set; }

    public DateTime ModelsUntil { get; set; }

    public IReadOnlyList<ChatGptModel> Models { get; set; } = [];

    public string? ModelsError { get; set; }

    /// <summary>The HTTP status of the last list (0: the backend was not reached).</summary>
    public int ModelsStatus { get; set; }
}

/// <summary>Where an account keeps its sign-in: one encrypted value only MatAi can read. The account hands it the token document as JSON (null: signed out);
/// encrypting it is the store's job.</summary>
public interface IChatGptTokenStore
{
    Task<string?> LoadAsync(CancellationToken ct);

    Task SaveAsync(string? json, CancellationToken ct);
}

/// <summary>
/// A ChatGPT account as a provider: MatAi signs in the way OpenAI's Codex CLI does, with the OAuth <b>device code</b> flow, and then uses the account instead of an
/// API key. Taken over from MatCMS Cloud (<c>MatCMS.Shared/Ai/ChatGptAccount.cs</c>): the flow, the traps, the headers; the calls themselves are MatAi's
/// (<see cref="ChatGptAdapter"/> speaks OpenAI's chat completions with tools and streams).
///
/// <para>The flow: OpenAI gives a user code; the person types it at <c>auth.openai.com/codex/device</c>; MatAi asks at most once per interval whether it was
/// confirmed; the authorization code is exchanged for tokens; the access token is renewed before it expires. The client id is the public one of the Codex CLI
/// (OpenAI offers no registration for this, and the backend is not documented): if OpenAI changes either, the sign-in stops and an API key is the way out.</para>
///
/// <para>Traps, all load-bearing: refresh tokens rotate and may be used once (a second use answers <c>refresh_token_reused</c> and the sign-in is dead), hence the
/// lock, the read again inside it, and that the tokens are never copied anywhere; a token the server refused is marked dead instead of being tried again; a
/// passing failure (network, 5xx, 429) never kills the sign-in; OpenAI's edge answers 530 to a library's default User-Agent, so every request names MatAi.</para>
/// </summary>
public sealed class ChatGptAccount
{
    /// <summary>The public OAuth client id of OpenAI's Codex CLI.</summary>
    public const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";

    public const string Originator = "matai";

    /// <summary>The account renews its access token this long before it expires.</summary>
    public static readonly TimeSpan RefreshSkew = TimeSpan.FromSeconds(120);

    /// <summary>The worker (every ten minutes) renews a token this long before it expires, and one that was not renewed for <see cref="RefreshEvery"/>.</summary>
    public static readonly TimeSpan RefreshAhead = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan RefreshEvery = TimeSpan.FromDays(7);

    /// <summary>
    /// The slugs the Codex CLI offers with a ChatGPT plan: what the route form suggests when the backend does not list the models (its <c>/models</c> is not
    /// documented and may change). The plain models first, newest first, then the -codex ones (tuned for the CLI's own instructions; MatAi sends its own).
    /// Only a suggestion, never chosen by the form itself: the account's own list wins, and a slug the plan does not offer is a 400.
    /// </summary>
    public static readonly IReadOnlyList<string> SuggestedModels =
        ["gpt-5.2", "gpt-5.1", "gpt-5", "gpt-5.2-codex", "gpt-5.1-codex-max", "gpt-5.1-codex", "gpt-5.1-codex-mini", "gpt-5-codex"];

    private static readonly TimeSpan LoginLifetime = TimeSpan.FromMinutes(15);
    private const int MaxTransportErrors = 6;

    private static readonly HashSet<string> PermanentCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "invalid_grant", "invalid_token", "invalid_request", "unauthorized_client", "refresh_token_reused", "refresh_token_expired", "refresh_token_invalidated",
    };

    private readonly IChatGptTokenStore _store;
    private readonly Func<HttpClient> _http;
    private readonly ChatGptEndpoints _ep;
    private readonly ChatGptLoginState _state;
    private readonly TimeProvider _time;
    private readonly Action<string>? _log;
    private readonly string _where;

    /// <param name="where">Where the person connects again, for the messages ("Profiles → ChatGPT").</param>
    public ChatGptAccount(IChatGptTokenStore store, Func<HttpClient> http, ChatGptEndpoints ep, ChatGptLoginState state, TimeProvider time, string where, Action<string>? log = null)
    {
        _store = store;
        _http = http;
        _ep = ep;
        _state = state;
        _time = time;
        _where = where;
        _log = log;
    }

    /// <summary>MatAi's own name: never a library default (OpenAI's edge answers that with 530).</summary>
    public static string UserAgent { get; } = "MatAi/" + (typeof(ChatGptAccount).Assembly.GetName().Version?.ToString(3) ?? "1");

    public string ResponsesUrl => _ep.BackendBase + "/responses";

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private string DeadMessage => $"The sign-in of the ChatGPT account expired or was revoked. Connect it again under {_where}.";

    private string NotConnected => $"The ChatGPT account is not connected. Connect it under {_where}.";

    /// <summary>The stored sign-in. <see cref="Dead"/>: the server refused the refresh token, the person has to connect again.</summary>
    internal sealed class TokenSet
    {
        public string AccessToken { get; set; } = string.Empty;

        public string RefreshToken { get; set; } = string.Empty;

        public string IdToken { get; set; } = string.Empty;

        public string AccountId { get; set; } = string.Empty;

        public string Email { get; set; } = string.Empty;

        public string Plan { get; set; } = string.Empty;

        public DateTime ExpiresAt { get; set; }

        public DateTime LastRefresh { get; set; }

        public DateTime ConnectedAt { get; set; }

        public bool Dead { get; set; }

        public string? Error { get; set; }

        /// <summary>Never a token: a token set may end up in a log line by mistake.</summary>
        public override string ToString() => Dead ? "dead" : "tokens";
    }

    // ---- the stored sign-in ---------------------------------------------------------------------------------------------

    private async Task<TokenSet?> LoadAsync(CancellationToken ct)
    {
        var json = await _store.LoadAsync(ct);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<TokenSet>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private Task SaveAsync(TokenSet? tokens, CancellationToken ct) => _store.SaveAsync(tokens is null ? null : JsonSerializer.Serialize(tokens), ct);

    public async Task<ChatGptStatus> GetStatusAsync(bool poll, CancellationToken ct = default)
    {
        if (poll)
        {
            await AdvanceLoginAsync(ct);
        }

        var t = await LoadAsync(ct);
        return new ChatGptStatus(t is { Dead: false }, Null(t?.Email), Null(t?.Plan), t?.ExpiresAt, t?.ConnectedAt, t is { LastRefresh.Year: > 1 } ? t.LastRefresh : null,
            t?.Error, _state.Pending, _state.LastLoginError);
    }

    /// <summary>Forgets the sign-in (and a login under way). OpenAI offers no revocation for this client: the tokens are gone from MatAi.</summary>
    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        await _state.Lock.WaitAsync(ct);
        try
        {
            _state.Pending = null;
            _state.LastLoginError = null;
            _state.Models = [];
            _state.ModelsUntil = default;
            _state.ModelsError = null;
            await SaveAsync(null, ct);
        }
        finally
        {
            _state.Lock.Release();
        }
    }

    public void CancelLogin()
    {
        _state.Pending = null;
        _state.LastLoginError = null;
    }

    // ---- the login: a user code, its confirmation, the tokens ----------------------------------------------------------------

    /// <summary>Asks OpenAI for a user code. The person types it at <see cref="ChatGptPendingLogin.VerificationUrl"/>; a later <see cref="GetStatusAsync"/> with
    /// <c>poll</c> notices the confirmation. Starting again replaces a login under way.</summary>
    public async Task<(ChatGptPendingLogin? Pending, string? Error)> StartLoginAsync(CancellationToken ct = default)
    {
        await _state.Lock.WaitAsync(ct);
        try
        {
            var r = await SendAsync(HttpMethod.Post, $"{_ep.Issuer}/api/accounts/deviceauth/usercode", Json(new { client_id = ClientId }), ct);
            if (r.NetError is not null)
            {
                return (null, "OpenAI cannot be reached: " + r.NetError);
            }

            var refused = r.Status switch
            {
                200 => null,
                404 => "OpenAI does not offer the device sign-in for this client.",
                429 => "OpenAI is slowing down the requests (too many). Try again in a minute.",
                _ => $"OpenAI did not start the sign-in (HTTP {r.Status}).",
            };
            if (refused is not null)
            {
                return (null, refused);
            }

            using var doc = ParseJson(r.Body);
            var root = doc?.RootElement;
            var deviceAuthId = Str(root, "device_auth_id");
            var userCode = Str(root, "user_code") ?? Str(root, "usercode");
            if (string.IsNullOrEmpty(deviceAuthId) || string.IsNullOrEmpty(userCode))
            {
                return (null, "OpenAI sent no code (an answer MatAi does not know).");
            }

            var interval = Math.Max(_ep.MinPollSeconds, IntervalOf(root));
            _state.Pending = new ChatGptPendingLogin
            {
                DeviceAuthId = deviceAuthId,
                UserCode = userCode,
                VerificationUrl = $"{_ep.Issuer}/codex/device",
                ExpiresAt = Now + LoginLifetime,
                IntervalSeconds = interval,
                NextPollAt = Now.AddSeconds(interval),
            };
            _state.LastLoginError = null;
            _state.TransportErrors = 0;
            return (_state.Pending, null);
        }
        finally
        {
            _state.Lock.Release();
        }
    }

    /// <summary>One step of a login under way: at most one request to OpenAI, and only once its interval has passed, however often a page asks.</summary>
    private async Task AdvanceLoginAsync(CancellationToken ct)
    {
        var p = _state.Pending;
        if (p is null)
        {
            return;
        }

        if (Now >= p.ExpiresAt)
        {
            _state.Pending = null;
            _state.LastLoginError = "The code expired. Start the sign-in again.";
            return;
        }

        if (Now < p.NextPollAt)
        {
            return;
        }

        await _state.Lock.WaitAsync(ct);
        try
        {
            p = _state.Pending;
            if (p is null || Now < p.NextPollAt)
            {
                return; // another request asked while this one waited
            }

            p.NextPollAt = Now.AddSeconds(p.IntervalSeconds);
            var r = await SendAsync(HttpMethod.Post, $"{_ep.Issuer}/api/accounts/deviceauth/token", Json(new { device_auth_id = p.DeviceAuthId, user_code = p.UserCode }), ct);
            if (r.NetError is not null)
            {
                if (++_state.TransportErrors >= MaxTransportErrors)
                {
                    FailLogin("OpenAI cannot be reached: " + r.NetError);
                }

                return;
            }

            _state.TransportErrors = 0;
            if (r.Status is 403 or 404)
            {
                return; // not confirmed yet
            }

            if (r.Status == 429)
            {
                p.NextPollAt = Now.AddSeconds(Math.Max(p.IntervalSeconds, 10));
                return;
            }

            if (r.Status != 200)
            {
                FailLogin($"OpenAI ended the sign-in (HTTP {r.Status}).");
                return;
            }

            using var doc = ParseJson(r.Body);
            var code = Str(doc?.RootElement, "authorization_code");
            var verifier = Str(doc?.RootElement, "code_verifier");
            if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(verifier))
            {
                FailLogin("OpenAI sent no authorization code.");
                return;
            }

            var x = await SendAsync(HttpMethod.Post, $"{_ep.Issuer}/oauth/token", Form(new()
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = $"{_ep.Issuer}/deviceauth/callback",
                ["client_id"] = ClientId,
                ["code_verifier"] = verifier,
            }), ct);
            if (x.NetError is not null || x.Status != 200)
            {
                FailLogin("OpenAI did not hand out the tokens" + (x.NetError is null ? $" (HTTP {x.Status}: {ErrorText(x.Body)})." : ": " + x.NetError));
                return;
            }

            using var td = ParseJson(x.Body);
            var t = new TokenSet { ConnectedAt = Now };
            if (!Apply(t, td?.RootElement, Now))
            {
                FailLogin("OpenAI sent no access token.");
                return;
            }

            await SaveAsync(t, ct);
            _state.Pending = null;
            _state.LastLoginError = null;
            _state.ModelsUntil = default;
            _log?.Invoke("ChatGPT account connected" + (t.Plan.Length > 0 ? $" (plan {t.Plan})" : string.Empty));
        }
        finally
        {
            _state.Lock.Release();
        }
    }

    private void FailLogin(string message)
    {
        _state.Pending = null;
        _state.LastLoginError = message;
        _log?.Invoke("ChatGPT sign-in failed: " + message);
    }

    // ---- the access token, renewed when needed ----------------------------------------------------------------------------

    /// <summary>A valid access token (renewed first when it expires within <see cref="RefreshSkew"/>, or when <paramref name="force"/>) and the account id.
    /// Never throws for the server's answers; the error is a sentence for people.</summary>
    public Task<ChatGptAccess> GetAccessTokenAsync(bool force = false, CancellationToken ct = default) => AccessAsync(force ? TimeSpan.MaxValue : RefreshSkew, null, ct);

    /// <summary>The worker's renewal: when the token expires within <see cref="RefreshAhead"/> or was not renewed for <see cref="RefreshEvery"/> (a refresh token
    /// that is used now and then stays alive). Null when nothing is stored or all is well; else the error.</summary>
    public async Task<string?> RefreshIfDueAsync(CancellationToken ct = default)
    {
        var t = await LoadAsync(ct);
        if (t is null)
        {
            return null;
        }

        if (t.Dead)
        {
            return t.Error ?? DeadMessage;
        }

        var last = t.LastRefresh.Year > 1 ? t.LastRefresh : t.ConnectedAt;
        var due = t.ExpiresAt <= Now + RefreshAhead || Now - last >= RefreshEvery;
        return due ? (await AccessAsync(RefreshAhead, RefreshEvery, ct)).Error : null;
    }

    private async Task<ChatGptAccess> AccessAsync(TimeSpan ahead, TimeSpan? every, CancellationToken ct)
    {
        bool Fresh(TokenSet t)
        {
            if (ahead == TimeSpan.MaxValue)
            {
                return false;
            }

            var last = t.LastRefresh.Year > 1 ? t.LastRefresh : t.ConnectedAt;
            return t.ExpiresAt > Now + ahead && (every is null || Now - last < every);
        }

        var t = await LoadAsync(ct);
        if (t is null)
        {
            return new ChatGptAccess(null, null, NotConnected);
        }

        if (t.Dead)
        {
            return new ChatGptAccess(null, null, t.Error ?? DeadMessage);
        }

        if (Fresh(t))
        {
            return new ChatGptAccess(t.AccessToken, t.AccountId, null);
        }

        await _state.Lock.WaitAsync(ct);
        try
        {
            // Another caller may have renewed the token while this one waited: sending the old refresh token again would kill the sign-in.
            var before = t.RefreshToken;
            t = await LoadAsync(ct);
            if (t is null)
            {
                return new ChatGptAccess(null, null, NotConnected);
            }

            if (t.Dead)
            {
                return new ChatGptAccess(null, null, t.Error ?? DeadMessage);
            }

            if (Fresh(t) || (ahead == TimeSpan.MaxValue && t.RefreshToken != before))
            {
                return new ChatGptAccess(t.AccessToken, t.AccountId, null);
            }

            if (string.IsNullOrEmpty(t.RefreshToken))
            {
                return await MarkDeadAsync(t, DeadMessage, ct);
            }

            var r = await SendAsync(HttpMethod.Post, $"{_ep.Issuer}/oauth/token", Form(new()
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = t.RefreshToken,
                ["client_id"] = ClientId,
            }), ct);

            if (r.NetError is null && r.Status == 200)
            {
                using var doc = ParseJson(r.Body);
                if (Apply(t, doc?.RootElement, Now))
                {
                    t.LastRefresh = Now;
                    t.Error = null;
                    await SaveAsync(t, ct);
                    _state.ModelsUntil = default;
                    return new ChatGptAccess(t.AccessToken, t.AccountId, null);
                }
            }

            var code = r.NetError is null ? ErrorCode(r.Body) : null;
            var permanent = r.NetError is null && (r.Status is 401 or 403 || (r.Status == 400 && PermanentCodes.Contains(code ?? string.Empty)));
            if (permanent)
            {
                _log?.Invoke($"ChatGPT refused the refresh ({r.Status} {code}): the sign-in is dead");
                return await MarkDeadAsync(t, code == "refresh_token_reused"
                    ? $"Another client used the sign-in of this ChatGPT account (the Codex CLI or another app with the same tokens). Connect it again under {_where}."
                    : DeadMessage, ct);
            }

            // Passing (network, 5xx, 429): the sign-in stays. A token that is still valid for a little while carries this call.
            _log?.Invoke($"ChatGPT token refresh failed for now: {(r.NetError is null ? "HTTP " + r.Status : r.NetError)}");
            if (t.ExpiresAt > Now.AddSeconds(10))
            {
                return new ChatGptAccess(t.AccessToken, t.AccountId, null);
            }

            return new ChatGptAccess(null, null, $"The sign-in of the ChatGPT account could not be renewed just now ({r.NetError ?? "HTTP " + r.Status}). Try again later.");
        }
        finally
        {
            _state.Lock.Release();
        }
    }

    private async Task<ChatGptAccess> MarkDeadAsync(TokenSet t, string message, CancellationToken ct)
    {
        t.Dead = true;
        t.Error = message;
        t.RefreshToken = string.Empty; // a refused refresh token is never sent again
        t.AccessToken = string.Empty;
        await SaveAsync(t, ct);
        return new ChatGptAccess(null, null, message);
    }

    // ---- the models (they fill the suggestions and the test) ------------------------------------------------------------------

    /// <summary>The HTTP status of the last list of the models (0: the backend was not reached; 200: listed).</summary>
    public int ModelsStatus => _state.ModelsStatus;

    /// <summary>The models the account offers; a failure is kept for a minute too, so a backend that does not answer cannot slow every page.</summary>
    public async Task<(IReadOnlyList<ChatGptModel> Models, string? Error)> ListModelsAsync(CancellationToken ct = default)
    {
        if (Now < _state.ModelsUntil)
        {
            return (_state.Models, _state.ModelsError);
        }

        var access = await GetAccessTokenAsync(false, ct);
        if (access.Token is null)
        {
            return ([], access.Error);
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{_ep.BackendBase}/models?client_version=1.0.0");
        ApplyBackendHeaders(req, access.Token, access.AccountId);
        var r = await SendAsync(req, ct);
        if (r.NetError is not null || r.Status != 200)
        {
            _state.Models = [];
            _state.ModelsError = r.NetError is not null ? "ChatGPT cannot be reached: " + r.NetError : $"ChatGPT did not list the models (HTTP {r.Status}: {ErrorText(r.Body)}).";
            _state.ModelsStatus = r.NetError is not null ? 0 : r.Status;
            _state.ModelsUntil = Now.AddMinutes(1);
            return (_state.Models, _state.ModelsError);
        }

        _state.Models = ParseModels(r.Body);
        _state.ModelsError = null;
        _state.ModelsStatus = 200;
        _state.ModelsUntil = Now.AddMinutes(10);
        return (_state.Models, null);
    }

    internal static List<ChatGptModel> ParseModels(string body)
    {
        var list = new List<ChatGptModel>();
        using var doc = ParseJson(body);
        if (doc is null)
        {
            return list;
        }

        var root = doc.RootElement;
        var arr = root.ValueKind == JsonValueKind.Array ? root
            : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("models", out var m) ? m
            : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d) ? d : default;
        if (arr.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var e in arr.EnumerateArray())
        {
            var slug = Str(e, "slug") ?? Str(e, "id");
            if (string.IsNullOrEmpty(slug) || list.Any(x => x.Slug == slug))
            {
                continue;
            }

            var visibility = Str(e, "visibility");
            if (visibility is not null && visibility != "list")
            {
                continue;
            }

            list.Add(new ChatGptModel(slug, Str(e, "display_name") ?? slug));
        }

        return list;
    }

    /// <summary>The headers the backend wants: the token, the account id as a header of its own, and who asks.</summary>
    public static void ApplyBackendHeaders(HttpRequestMessage req, string token, string? accountId)
    {
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (!string.IsNullOrEmpty(accountId))
        {
            req.Headers.TryAddWithoutValidation("ChatGPT-Account-ID", accountId);
        }

        req.Headers.TryAddWithoutValidation("originator", Originator);
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("OpenAI-Beta", "responses=experimental");
    }

    public HttpClient Client() => _http();

    // ---- token documents ---------------------------------------------------------------------------------------------------

    /// <summary>Takes the tokens of a token answer into <paramref name="t"/>; false without an access token. The expiry and the account come from the claims of
    /// the tokens (<c>expires_in</c> is only the fallback). Nothing here checks a signature: the tokens came straight from OpenAI over TLS and MatAi only reads
    /// what it shows.</summary>
    internal static bool Apply(TokenSet t, JsonElement? root, DateTime now)
    {
        var access = Str(root, "access_token");
        if (string.IsNullOrEmpty(access))
        {
            return false;
        }

        t.AccessToken = access;
        if (Str(root, "refresh_token") is { Length: > 0 } rt)
        {
            t.RefreshToken = rt; // rotated; the old one stays only when no new one came
        }

        if (Str(root, "id_token") is { Length: > 0 } it)
        {
            t.IdToken = it;
        }

        var ac = Claims(t.AccessToken);
        var ic = Claims(t.IdToken);
        DateTime? exp = ac is { } a && a.TryGetProperty("exp", out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var unix)
            ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime
            : null;
        if (exp is null && root is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("expires_in", out var ei) && ei.ValueKind == JsonValueKind.Number)
        {
            exp = now.AddSeconds(ei.GetInt64());
        }

        t.ExpiresAt = exp ?? now.AddMinutes(30);

        if ((AuthClaim(ac) ?? AuthClaim(ic)) is { } auth)
        {
            if (Str(auth, "chatgpt_account_id") is { Length: > 0 } id)
            {
                t.AccountId = id;
            }

            if (Str(auth, "chatgpt_plan_type") is { Length: > 0 } plan)
            {
                t.Plan = plan;
            }
        }

        t.Email = Str(ic, "email") ?? (ac is { } a2 && a2.TryGetProperty("https://api.openai.com/profile", out var profile) ? Str(profile, "email") : null) ?? t.Email;
        return true;
    }

    private static JsonElement? AuthClaim(JsonElement? claims)
        => claims is { } c && c.TryGetProperty("https://api.openai.com/auth", out var a) && a.ValueKind == JsonValueKind.Object ? a : null;

    private static JsonElement? Claims(string? jwt)
    {
        var parts = (jwt ?? string.Empty).Split('.');
        if (parts.Length < 2)
        {
            return null;
        }

        var p = parts[1].Replace('-', '+').Replace('_', '/');
        p = p.PadRight(p.Length + ((4 - (p.Length % 4)) % 4), '=');
        try
        {
            using var d = JsonDocument.Parse(Convert.FromBase64String(p));
            return d.RootElement.ValueKind == JsonValueKind.Object ? d.RootElement.Clone() : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    // ---- HTTP ---------------------------------------------------------------------------------------------------------------

    private sealed record Reply(int Status, string Body, string? NetError);

    private static StringContent Json(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    private static FormUrlEncodedContent Form(Dictionary<string, string> f) => new(f);

    private Task<Reply> SendAsync(HttpMethod method, string url, HttpContent content, CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, url) { Content = content };
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        return SendAndDisposeAsync(req, ct);
    }

    private async Task<Reply> SendAndDisposeAsync(HttpRequestMessage req, CancellationToken ct)
    {
        using (req)
        {
            return await SendAsync(req, ct);
        }
    }

    private async Task<Reply> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            using var resp = await _http().SendAsync(req, cts.Token);
            return new Reply((int)resp.StatusCode, await ReadCappedAsync(resp, cts.Token), null);
        }
        catch (HttpRequestException ex)
        {
            return new Reply(0, string.Empty, ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Reply(0, string.Empty, "no answer within 20 s");
        }
    }

    /// <summary>The body, never more than 1 MiB: these are small JSON answers, and a server that misbehaves must not fill the memory.</summary>
    internal static async Task<string> ReadCappedAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        await using var s = await resp.Content.ReadAsStreamAsync(ct);
        var buf = new byte[1024 * 1024];
        var n = 0;
        while (n < buf.Length)
        {
            var k = await s.ReadAsync(buf.AsMemory(n), ct);
            if (k == 0)
            {
                break;
            }

            n += k;
        }

        return Encoding.UTF8.GetString(buf, 0, n);
    }

    private static JsonDocument? ParseJson(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement? e, string name)
        => e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null
            : null;

    private static string? Null(string? s) => string.IsNullOrEmpty(s) ? null : s;

    private static int IntervalOf(JsonElement? root) => int.TryParse(Str(root, "interval")?.Trim(), out var n) && n > 0 ? n : 5;

    /// <summary>OpenAI's error documents: <c>{"error":"invalid_grant"}</c> or <c>{"error":{"code":"…","message":"…"}}</c>.</summary>
    public static string? ErrorCode(string body)
    {
        using var doc = ParseJson(body);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!doc.RootElement.TryGetProperty("error", out var e))
        {
            return Str(doc.RootElement, "code");
        }

        return e.ValueKind == JsonValueKind.String ? e.GetString() : Str(e, "code") ?? Str(e, "type");
    }

    public static string ErrorText(string body)
    {
        using var doc = ParseJson(body);
        if (doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            var r = doc.RootElement;
            if (Str(r, "detail") is { Length: > 0 } d)
            {
                return ProviderHttp.Cut(d, 300);
            }

            if (r.TryGetProperty("error", out var e))
            {
                if (e.ValueKind == JsonValueKind.String)
                {
                    return ProviderHttp.Cut(Str(r, "error_description") ?? e.GetString() ?? string.Empty, 300);
                }

                if (Str(e, "message") is { Length: > 0 } m)
                {
                    return ProviderHttp.Cut(m, 300);
                }
            }
        }

        return string.IsNullOrWhiteSpace(body) ? "no details" : ProviderHttp.Cut(body, 300);
    }
}
