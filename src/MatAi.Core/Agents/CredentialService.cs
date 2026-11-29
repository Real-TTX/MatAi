using System.Text.RegularExpressions;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Security;
using Microsoft.EntityFrameworkCore;

namespace MatAi.Core.Agents;

/// <summary>What a person enters for a credential. <see cref="Secret"/> empty on a change keeps the stored one; <see cref="Generate"/> makes a new SSH key.</summary>
public sealed record CredentialInput(
    string Name,
    CredentialKind Kind,
    string? Host = null,
    int? Port = null,
    string? Username = null,
    string? BaseUrl = null,
    string? HeaderName = null,
    string? Scheme = null,
    string? Secret = null,
    string? Passphrase = null,
    bool Generate = false,
    string? Note = null);

/// <summary>A credential with its secret in plain text, for a tool that is about to use it; never leaves MatAi.Core's tools.</summary>
public sealed record UnlockedCredential(Credential Credential, string? Secret, string? Passphrase);

/// <summary>
/// The vault: credentials that agents may use without seeing them. A secret is encrypted with the app's Data Protection keys (<see cref="ISecretProtector"/>) when
/// it is saved and only decrypted by a tool that runs (<see cref="UnlockAsync"/>); a page never gets it back. An SSH key is made here (ed25519) or imported, its
/// public key can be shown; the host key a host shows first is pinned. Deleting keeps the row (the log names it) and ends every grant.
/// </summary>
public sealed partial class CredentialService
{
    private readonly MatAiDbContext _db;
    private readonly ISecretProtector _protector;

    public CredentialService(MatAiDbContext db, ISecretProtector protector)
    {
        _db = db;
        _protector = protector;
    }

    public Task<List<Credential>> ListAsync(CancellationToken ct = default)
        => _db.Credentials.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct);

    public Task<Credential?> FindAsync(long id, CancellationToken ct = default)
        => _db.Credentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);

    /// <summary>How many agents may use each credential, by its id.</summary>
    public async Task<Dictionary<long, int>> GrantCountsAsync(CancellationToken ct = default)
        => await _db.AgentCredentials.AsNoTracking().Where(g => g.Agent!.UpdateState != UpdateState.Deleted)
            .GroupBy(g => g.CredentialId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);

    /// <summary>The checks of <paramref name="input"/>, by field (an empty key is about the whole form).</summary>
    public async Task<List<(string Field, string Message)>> ValidateAsync(long? id, CredentialInput input, Credential? current, CancellationToken ct = default)
    {
        var errors = new List<(string, string)>();
        var name = input.Name?.Trim() ?? string.Empty;
        if (!NamePattern().IsMatch(name))
        {
            errors.Add(("Name", "Use 1 to 64 small letters, digits, - and _, starting with a letter or digit."));
        }
        else if (await _db.Credentials.AnyAsync(c => c.Name == name && c.Id != (id ?? 0), ct))
        {
            errors.Add(("Name", "Another credential has this name."));
        }

        if (current is not null && current.Kind != input.Kind)
        {
            errors.Add(("Kind", "The kind of a credential cannot change. Add a new one."));
        }

        var creating = current is null;
        var hasSecret = !string.IsNullOrWhiteSpace(input.Secret);
        switch (input.Kind)
        {
            case CredentialKind.SshKey or CredentialKind.SshPassword:
                if (string.IsNullOrWhiteSpace(input.Host) || !HostPattern().IsMatch(input.Host.Trim()))
                {
                    errors.Add(("Host", "Enter the host name or address of the server."));
                }

                if (input.Port is { } port && (port < 1 || port > 65535))
                {
                    errors.Add(("Port", "The port is a number from 1 to 65535."));
                }

                if (string.IsNullOrWhiteSpace(input.Username) || !UserPattern().IsMatch(input.Username.Trim()))
                {
                    errors.Add(("Username", "Enter the user on the server (letters, digits, . _ -)."));
                }

                if (input.Kind == CredentialKind.SshPassword && creating && !hasSecret)
                {
                    errors.Add(("Secret", "Enter the password."));
                }

                if (input.Kind == CredentialKind.SshKey && hasSecret && !input.Generate && SshKeys.Inspect(input.Secret!, input.Passphrase, string.Empty).Error is { } keyError)
                {
                    errors.Add(("Secret", keyError));
                }

                if (input.Kind == CredentialKind.SshKey && creating && !hasSecret && !input.Generate)
                {
                    errors.Add(("Secret", "Make a new key or paste a private key."));
                }

                break;

            case CredentialKind.ApiToken or CredentialKind.McpServer:
                if (!Uri.TryCreate(input.BaseUrl?.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(url.UserInfo) || !string.IsNullOrEmpty(url.Fragment))
                {
                    errors.Add(("BaseUrl", "Enter the address with http:// or https:// (no user name, no #)."));
                }

                if (input.Kind == CredentialKind.ApiToken)
                {
                    if (!string.IsNullOrWhiteSpace(input.HeaderName) && !HeaderPattern().IsMatch(input.HeaderName.Trim()))
                    {
                        errors.Add(("HeaderName", "A header name has letters, digits and -."));
                    }

                    if (!string.IsNullOrWhiteSpace(input.Scheme) && !HeaderPattern().IsMatch(input.Scheme.Trim()))
                    {
                        errors.Add(("Scheme", "The scheme is one word (Bearer, Token) or empty."));
                    }

                    if (creating && !hasSecret)
                    {
                        errors.Add(("Secret", "Enter the token."));
                    }
                }

                break;
        }

        if (hasSecret && (input.Secret!.Length > 16_000 || input.Secret.Contains('\0')))
        {
            errors.Add(("Secret", "The secret is too long."));
        }

        if (input.Note is { Length: > 500 })
        {
            errors.Add(("Note", "Keep the note to 500 characters."));
        }

        return errors;
    }

    /// <summary>Saves a credential (a new SSH key when it asks for one); the errors by field otherwise.</summary>
    public async Task<(Credential? Credential, List<(string Field, string Message)> Errors)> SaveAsync(long? id, CredentialInput input, CancellationToken ct = default)
    {
        var credential = id is null ? null : await _db.Credentials.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (id is not null && credential is null)
        {
            return (null, [(string.Empty, "The credential no longer exists.")]);
        }

        var errors = await ValidateAsync(id, input, credential, ct);
        if (errors.Count > 0)
        {
            return (null, errors);
        }

        var creating = credential is null;
        credential ??= new Credential { Kind = input.Kind };
        credential.Name = input.Name.Trim();
        credential.Note = Blank(input.Note);
        if (credential.IsSsh)
        {
            var host = input.Host!.Trim();
            var port = input.Port ?? 22;
            if (!creating && (credential.Host != host || (credential.Port ?? 22) != port))
            {
                // Another server: the host key it shows is met anew.
                credential.HostKey = null;
            }

            credential.Host = host;
            credential.Port = port == 22 ? null : port;
            credential.Username = input.Username!.Trim();
        }
        else
        {
            credential.BaseUrl = input.BaseUrl!.Trim();
            if (credential.Kind == CredentialKind.ApiToken)
            {
                credential.HeaderName = Blank(input.HeaderName) ?? "Authorization";
                credential.Scheme = input.Scheme is null && creating ? "Bearer" : Blank(input.Scheme);
            }
        }

        if (credential.Kind == CredentialKind.SshKey && (input.Generate || !string.IsNullOrWhiteSpace(input.Secret)))
        {
            var pair = input.Generate
                ? SshKeys.Generate("matai:" + credential.Name)
                : SshKeys.Inspect(input.Secret!, input.Passphrase, "matai:" + credential.Name).Key!;
            credential.SecretProtected = _protector.Protect(pair.PrivateKey);
            credential.PassphraseProtected = input.Generate ? null : _protector.ProtectNullable(Blank(input.Passphrase));
            credential.PublicKey = pair.PublicKey;
            credential.Fingerprint = pair.Fingerprint;
        }
        else if (credential.Kind != CredentialKind.SshKey && !string.IsNullOrWhiteSpace(input.Secret))
        {
            credential.SecretProtected = _protector.Protect(input.Secret.Trim());
        }

        if (creating)
        {
            _db.Credentials.Add(credential);
        }

        await _db.SaveChangesAsync(ct);
        return (credential, []);
    }

    /// <summary>Forgets the pinned host key (the server was set up again): the next connection pins the key it shows.</summary>
    public async Task<bool> ForgetHostKeyAsync(long id, CancellationToken ct = default)
        => await _db.Credentials.Where(c => c.Id == id).ExecuteUpdateAsync(s => s.SetProperty(c => c.HostKey, (string?)null).SetProperty(c => c.UpdateDate, DateTime.UtcNow), ct) > 0;

    /// <summary>Deletes a credential: every grant ends at once, the row stays for the log (its secret is wiped).</summary>
    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        var credential = await _db.Credentials.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (credential is null)
        {
            return false;
        }

        await _db.AgentCredentials.IgnoreQueryFilters().Where(g => g.CredentialId == id).ExecuteDeleteAsync(ct);
        credential.SecretProtected = null;
        credential.PassphraseProtected = null;
        _db.Credentials.Remove(credential);
        await _db.SaveChangesAsync(ct);
        return true;
    }

    // ------------------------------------------------------------------ for the tools

    /// <summary>The credentials an agent may use (its grants), without their secrets.</summary>
    public Task<List<Credential>> GrantedAsync(long agentId, CancellationToken ct = default)
        => _db.AgentCredentials.AsNoTracking().Where(g => g.AgentId == agentId).Select(g => g.Credential!).OrderBy(c => c.Name).ToListAsync(ct);

    /// <summary>A granted credential with its secret, for the tool that runs now; null when it is not granted to the agent (or gone).</summary>
    public async Task<UnlockedCredential?> UnlockAsync(long agentId, long credentialId, CancellationToken ct = default)
    {
        var credential = await _db.AgentCredentials.AsNoTracking().Where(g => g.AgentId == agentId && g.CredentialId == credentialId).Select(g => g.Credential!).FirstOrDefaultAsync(ct);
        return credential is null ? null : new UnlockedCredential(credential, _protector.UnprotectNullable(credential.SecretProtected), _protector.UnprotectNullable(credential.PassphraseProtected));
    }

    /// <summary>Counts a use and, the first time a host answers, pins its host key.</summary>
    public async Task RecordUseAsync(long credentialId, string? hostKey, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        await _db.Credentials.Where(c => c.Id == credentialId).ExecuteUpdateAsync(s => s.SetProperty(c => c.UseCount, c => c.UseCount + 1).SetProperty(c => c.LastUsedUtc, now), ct);
        if (hostKey is not null)
        {
            await _db.Credentials.Where(c => c.Id == credentialId && c.HostKey == null).ExecuteUpdateAsync(s => s.SetProperty(c => c.HostKey, hostKey), ct);
        }
    }

    /// <summary>Where a credential reaches: <c>user@host:port</c>, or its address.</summary>
    public static string TargetOf(Credential credential)
        => credential.IsSsh
            ? $"{credential.Username}@{credential.Host}{(credential.Port is { } p && p != 22 ? ":" + p : string.Empty)}"
            : credential.BaseUrl ?? string.Empty;

    /// <summary>How a kind is called on the pages.</summary>
    public static string KindLabel(CredentialKind kind) => kind switch
    {
        CredentialKind.SshKey => "SSH key",
        CredentialKind.SshPassword => "SSH password",
        CredentialKind.ApiToken => "API token",
        CredentialKind.McpServer => "MCP server",
        _ => kind.ToString(),
    };

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^[A-Za-z0-9]([A-Za-z0-9.\-]{0,252}[A-Za-z0-9])?$|^\[?[0-9A-Fa-f:]{2,45}\]?$")]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9._\-]{0,127}$")]
    private static partial Regex UserPattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,99}$")]
    private static partial Regex HeaderPattern();
}
