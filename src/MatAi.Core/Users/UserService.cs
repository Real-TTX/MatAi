using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Files;
using MatAi.Core.Security;
using Microsoft.EntityFrameworkCore;

namespace MatAi.Core.Users;

/// <summary>How a check of the password ended.</summary>
public enum SignInOutcome
{
    Success,
    SecondFactor,
    Failed,
    LockedOut,
    Inactive,
}

public sealed record SignInCheck(SignInOutcome Outcome, User? User);

/// <summary>A person as MatIdentity names them (the claims of the ID token).</summary>
public sealed record ExternalPerson(string Subject, string? Email, string? Name, string? PreferredUserName, string? Role);

/// <summary>The answer to a sign-in through MatIdentity: the user, an account that has to prove itself first (<see cref="LinkUserId"/>), or a refusal.</summary>
public sealed record ExternalSignIn(User? User, long? LinkUserId, string? Error)
{
    public bool Refused => Error is not null;
}

public sealed record UserInput(string Username, string DisplayName, string? Email, UserRole Role, bool IsActive);

/// <summary>
/// The people of MatAi: create, change, the password and its lockout, the theme, the authenticator app and the link with MatIdentity.
/// The rules of a password (at least 8 characters, not the user name) are here, for every page that sets one.
/// </summary>
public sealed class UserService
{
    public const int MinPasswordLength = 8;
    public const int MaxFailedSignIns = 5;
    public static readonly TimeSpan LockoutTime = TimeSpan.FromMinutes(5);

    private static readonly Lazy<string> DummyHash = new(() => new Pbkdf2PasswordHasher().Hash(Guid.NewGuid().ToString()));

    private readonly MatAiDbContext _db;
    private readonly IPasswordHasher _hasher;
    private readonly ISecretProtector _protector;
    private readonly ChatFileService _files;

    public UserService(MatAiDbContext db, IPasswordHasher hasher, ISecretProtector protector, ChatFileService files)
    {
        _files = files;
        _db = db;
        _hasher = hasher;
        _protector = protector;
    }

    public Task<int> CountAsync(CancellationToken ct = default) => _db.Users.CountAsync(ct);

    public Task<int> CountActiveAdminsAsync(CancellationToken ct = default) => _db.Users.CountAsync(u => u.IsActive && u.Role == UserRole.Admin, ct);

    public Task<User?> FindAsync(long id, CancellationToken ct = default) => _db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);

    /// <summary>The active person MatIdentity knows by <paramref name="subject"/> (linked at their sign-in through MatIdentity), or null.</summary>
    public Task<User?> FindByExternalSubjectAsync(string subject, CancellationToken ct = default)
        => _db.Users.FirstOrDefaultAsync(u => u.ExternalSubject == subject && u.IsActive, ct);

    public Task<bool> UsernameExistsAsync(string username, CancellationToken ct = default)
        => _db.Users.AnyAsync(u => u.Username.ToLower() == username.Trim().ToLower(), ct);

    public Task<List<User>> ListAsync(CancellationToken ct = default) => _db.Users.AsNoTracking().OrderBy(u => u.DisplayName).ThenBy(u => u.Username).ToListAsync(ct);

    /// <summary>The problem of a new password, or null when it is good enough.</summary>
    public static string? CheckPassword(string? password, string? username)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
        {
            return $"Use at least {MinPasswordLength} characters.";
        }

        if (password.Length > 256)
        {
            return "Use at most 256 characters.";
        }

        return !string.IsNullOrEmpty(username) && string.Equals(password, username, StringComparison.OrdinalIgnoreCase) ? "The password must not be the user name." : null;
    }

    public async Task<User> CreateAsync(string username, string displayName, string? email, string? password, UserRole role, bool mustChangePassword, CancellationToken ct = default)
    {
        var user = new User
        {
            Username = username.Trim(),
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? username.Trim() : displayName.Trim(),
            Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim(),
            PasswordHash = string.IsNullOrEmpty(password) ? null : _hasher.Hash(password),
            Role = role,
            MustChangePassword = mustChangePassword,
        };
        _db.Users.Add(user);
        await _db.SaveChangesAsync(ct);
        return user;
    }

    /// <summary>Changes name, address, role and state. Refuses to take away the last active administrator.</summary>
    public async Task<string?> UpdateAsync(long id, UserInput input, CancellationToken ct = default)
    {
        var user = await FindAsync(id, ct);
        if (user is null)
        {
            return "The person does not exist.";
        }

        if (user.Role == UserRole.Admin && user.IsActive && (input.Role != UserRole.Admin || !input.IsActive) && await CountActiveAdminsAsync(ct) <= 1)
        {
            return "This is the last active administrator.";
        }

        if (!string.Equals(user.Username, input.Username.Trim(), StringComparison.OrdinalIgnoreCase) && await UsernameExistsAsync(input.Username, ct))
        {
            return "This user name is taken.";
        }

        user.Username = input.Username.Trim();
        user.DisplayName = string.IsNullOrWhiteSpace(input.DisplayName) ? user.Username : input.DisplayName.Trim();
        user.Email = string.IsNullOrWhiteSpace(input.Email) ? null : input.Email.Trim();
        user.Role = input.Role;
        user.IsActive = input.IsActive;
        await _db.SaveChangesAsync(ct);
        return null;
    }

    public async Task<string?> DeleteAsync(long id, CancellationToken ct = default)
    {
        var user = await FindAsync(id, ct);
        if (user is null)
        {
            return "The person does not exist.";
        }

        if (user.Role == UserRole.Admin && user.IsActive && await CountActiveAdminsAsync(ct) <= 1)
        {
            return "This is the last active administrator.";
        }

        await _db.UserSessions.Where(s => s.UserId == id).ExecuteDeleteAsync(ct);
        await _db.ChatMessages.Where(m => m.Conversation!.UserId == id).ExecuteDeleteAsync(ct);
        await _db.Conversations.Where(c => c.UserId == id).ExecuteDeleteAsync(ct);
        await _files.DeleteOfUserAsync(id, ct);
        _db.Users.Remove(user);
        await _db.SaveChangesAsync(ct);
        return null;
    }

    public async Task SetPasswordAsync(long id, string password, bool mustChange, CancellationToken ct = default)
    {
        var user = await FindAsync(id, ct) ?? throw new InvalidOperationException("The person does not exist.");
        user.PasswordHash = _hasher.Hash(password);
        user.MustChangePassword = mustChange;
        user.FailedSignIns = 0;
        user.LockedUntil = null;
        await _db.SaveChangesAsync(ct);
    }

    public async Task<bool> VerifyPasswordAsync(long id, string password, CancellationToken ct = default)
    {
        var user = await FindAsync(id, ct);
        return user?.PasswordHash is { } hash && _hasher.Verify(password, hash);
    }

    /// <summary>
    /// The password check of the sign-in form (by user name or e-mail): five wrong passwords lock the account for five minutes, so nobody can try passwords by the thousand.
    /// </summary>
    public async Task<SignInCheck> CheckPasswordAsync(string login, string password, CancellationToken ct = default)
    {
        var name = login.Trim().ToLower();
        var matches = await _db.Users.Where(u => u.Username.ToLower() == name || (u.Email != null && u.Email.ToLower() == name)).ToListAsync(ct);
        var user = matches.FirstOrDefault(u => u.Username.ToLower() == name) ?? (matches.Count == 1 ? matches[0] : null);
        if (user is null)
        {
            // The same work as for a known user, so the time does not tell which names exist.
            _hasher.Verify(password, DummyHash.Value);
            return new SignInCheck(SignInOutcome.Failed, null);
        }

        if (user.LockedUntil is { } until && until > DateTime.UtcNow)
        {
            return new SignInCheck(SignInOutcome.LockedOut, user);
        }

        if (user.PasswordHash is null || !_hasher.Verify(password, user.PasswordHash))
        {
            user.FailedSignIns++;
            if (user.FailedSignIns >= MaxFailedSignIns)
            {
                user.LockedUntil = DateTime.UtcNow.Add(LockoutTime);
                user.FailedSignIns = 0;
            }

            await _db.SaveChangesAsync(ct);
            return new SignInCheck(SignInOutcome.Failed, user);
        }

        if (!user.IsActive)
        {
            return new SignInCheck(SignInOutcome.Inactive, user);
        }

        user.FailedSignIns = 0;
        user.LockedUntil = null;
        await _db.SaveChangesAsync(ct);
        return new SignInCheck(user.HasTwoFactor ? SignInOutcome.SecondFactor : SignInOutcome.Success, user);
    }

    public async Task MarkSignedInAsync(long id, CancellationToken ct = default)
    {
        var user = await FindAsync(id, ct);
        if (user is not null)
        {
            user.LastSignInUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
    }

    public async Task<User?> SetThemeAsync(long id, string theme, CancellationToken ct = default)
    {
        var user = await FindAsync(id, ct);
        if (user is not null)
        {
            user.Theme = theme;
            await _db.SaveChangesAsync(ct);
        }

        return user;
    }

    public async Task UpdateOwnAsync(long id, string displayName, string? email, CancellationToken ct = default)
    {
        var user = await FindAsync(id, ct) ?? throw new InvalidOperationException("The person does not exist.");
        user.DisplayName = string.IsNullOrWhiteSpace(displayName) ? user.Username : displayName.Trim();
        user.Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        await _db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ the second step (an authenticator app)

    /// <summary>Turns the authenticator app on when <paramref name="code"/> fits the new secret; returns whether it did.</summary>
    public async Task<bool> EnableTwoFactorAsync(long id, string secret, string code, CancellationToken ct = default)
    {
        var user = await FindAsync(id, ct);
        if (user is null || Totp.Verify(secret, code, DateTimeOffset.UtcNow, 0) is not { } step)
        {
            return false;
        }

        user.TotpSecret = _protector.Protect(secret);
        user.TotpLastStep = step;
        await _db.SaveChangesAsync(ct);
        return true;
    }

    public async Task DisableTwoFactorAsync(long id, CancellationToken ct = default)
    {
        var user = await FindAsync(id, ct);
        if (user is not null)
        {
            user.TotpSecret = null;
            user.TotpLastStep = 0;
            await _db.SaveChangesAsync(ct);
        }
    }

    /// <summary>Checks a code of the authenticator app; a code works once.</summary>
    public async Task<bool> VerifyTwoFactorAsync(long id, string code, CancellationToken ct = default)
    {
        var user = await FindAsync(id, ct);
        if (user?.TotpSecret is null || !user.IsActive)
        {
            return false;
        }

        if (user.LockedUntil is { } until && until > DateTime.UtcNow)
        {
            return false;
        }

        var step = Totp.Verify(_protector.Unprotect(user.TotpSecret), code, DateTimeOffset.UtcNow, user.TotpLastStep);
        if (step is null)
        {
            user.FailedSignIns++;
            if (user.FailedSignIns >= MaxFailedSignIns)
            {
                user.LockedUntil = DateTime.UtcNow.Add(LockoutTime);
                user.FailedSignIns = 0;
            }

            await _db.SaveChangesAsync(ct);
            return false;
        }

        user.TotpLastStep = step.Value;
        user.FailedSignIns = 0;
        await _db.SaveChangesAsync(ct);
        return true;
    }

    // ------------------------------------------------------------------ MatIdentity

    /// <summary>
    /// A person who signed in at MatIdentity: the account linked with the subject; else, when exactly one active account that is not linked has the same address or
    /// user name, that account has to prove itself with its password first (<see cref="ExternalSignIn.LinkUserId"/>, it is NOT linked here); else a new account.
    /// The claim <c>role</c> decides the role when it is there (<c>admin</c> or <c>user</c>).
    /// </summary>
    public async Task<ExternalSignIn> SignInExternalAsync(ExternalPerson person, CancellationToken ct = default)
    {
        var linked = await _db.Users.FirstOrDefaultAsync(u => u.ExternalSubject == person.Subject, ct);
        if (linked is not null)
        {
            if (!linked.IsActive)
            {
                return new ExternalSignIn(null, null, "This account is disabled.");
            }

            ApplyRole(linked, person.Role);
            linked.LastSignInUtc = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            return new ExternalSignIn(linked, null, null);
        }

        var keys = new[] { person.Email, person.PreferredUserName }.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k!.Trim().ToLower()).Distinct().ToList();
        if (keys.Count > 0)
        {
            var matches = await _db.Users.Where(u => keys.Contains(u.Username.ToLower()) || (u.Email != null && keys.Contains(u.Email.ToLower()))).ToListAsync(ct);
            if (matches.Count > 1)
            {
                return new ExternalSignIn(null, null, "Several accounts here have this address; an administrator has to link one.");
            }

            if (matches.Count == 1)
            {
                var match = matches[0];
                if (!match.IsActive)
                {
                    return new ExternalSignIn(null, null, "This account is disabled.");
                }

                if (match.ExternalSubject is not null)
                {
                    return new ExternalSignIn(null, null, "The account with this address is linked with another person of MatIdentity.");
                }

                return new ExternalSignIn(null, match.Id, null);
            }
        }

        var username = await FreeUsernameAsync(person.PreferredUserName ?? person.Email ?? "user", ct);
        var user = new User
        {
            Username = username,
            DisplayName = string.IsNullOrWhiteSpace(person.Name) ? username : person.Name.Trim(),
            Email = string.IsNullOrWhiteSpace(person.Email) ? null : person.Email.Trim(),
            ExternalSubject = person.Subject,
            Role = UserRole.User,
            LastSignInUtc = DateTime.UtcNow,
        };
        ApplyRole(user, person.Role);
        _db.Users.Add(user);
        await _db.SaveChangesAsync(ct);
        return new ExternalSignIn(user, null, null);
    }

    /// <summary>Links an account that proved itself with its password to the person of MatIdentity.</summary>
    public async Task<User?> LinkExternalAsync(long id, ExternalPerson person, CancellationToken ct = default)
    {
        var user = await FindAsync(id, ct);
        if (user is null || user.ExternalSubject is not null || await _db.Users.AnyAsync(u => u.ExternalSubject == person.Subject, ct))
        {
            return null;
        }

        user.ExternalSubject = person.Subject;
        ApplyRole(user, person.Role);
        await _db.SaveChangesAsync(ct);
        return user;
    }

    private static void ApplyRole(User user, string? role)
    {
        if (string.Equals(role, "admin", StringComparison.OrdinalIgnoreCase))
        {
            user.Role = UserRole.Admin;
        }
        else if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
        {
            user.Role = UserRole.User;
        }
    }

    private async Task<string> FreeUsernameAsync(string wish, CancellationToken ct)
    {
        var name = new string(wish.Trim().Where(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '@' or '-').ToArray());
        name = name.Length == 0 ? "user" : name[..Math.Min(name.Length, 100)];
        var candidate = name;
        for (var i = 2; await UsernameExistsAsync(candidate, ct); i++)
        {
            candidate = name + i;
        }

        return candidate;
    }
}
