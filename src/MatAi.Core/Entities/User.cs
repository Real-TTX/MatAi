namespace MatAi.Core.Entities;

/// <summary>A person who can sign in to MatAi: administrators manage the gateway, users chat. With MatIdentity the person may also come from there (<see cref="ExternalSubject"/>).</summary>
public class User : AuditableEntity
{
    public string Username { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    public string? Email { get; set; }

    /// <summary>PBKDF2 hash; null for a person who only signs in through MatIdentity.</summary>
    public string? PasswordHash { get; set; }

    public UserRole Role { get; set; } = UserRole.User;

    public bool IsActive { get; set; } = true;

    public bool MustChangePassword { get; set; }

    /// <summary>system, light or dark.</summary>
    public string Theme { get; set; } = "system";

    /// <summary>The secret of the authenticator app, protected with Data Protection; null while the second step is off.</summary>
    public string? TotpSecret { get; set; }

    /// <summary>The last 30-second step a code was used for: a code works only once.</summary>
    public long TotpLastStep { get; set; }

    /// <summary>The subject (<c>sub</c>) at MatIdentity this account is linked with.</summary>
    public string? ExternalSubject { get; set; }

    public int FailedSignIns { get; set; }

    public DateTime? LockedUntil { get; set; }

    public DateTime? LastSignInUtc { get; set; }

    public List<UserSession> Sessions { get; set; } = [];

    public bool HasTwoFactor => !string.IsNullOrEmpty(TotpSecret);
}

/// <summary>
/// A sign-in session kept in SQLite on the data volume, so it survives a restart of the container. The cookie only carries <see cref="Token"/>.
/// A session that came from MatIdentity keeps its ID token (for the sign-out there) and its <c>sid</c> (for the back-channel logout).
/// </summary>
public class UserSession : AuditableEntity
{
    /// <summary>Opaque, unguessable session token (UUID). Stored in the auth cookie.</summary>
    public string Token { get; set; } = string.Empty;

    public long UserId { get; set; }

    public User? User { get; set; }

    public DateTime ExpiresAt { get; set; }

    public DateTime LastSeenAt { get; set; }

    public string? UserAgent { get; set; }

    public string? IpAddress { get; set; }

    public string? IdToken { get; set; }

    public string? IdentitySessionId { get; set; }
}

/// <summary>A line of the activity list: who changed what (never a secret, never a prompt).</summary>
public class ActivityEntry : AuditableEntity
{
    public ActivityKind Kind { get; set; }

    public string? Username { get; set; }

    public string? Detail { get; set; }

    public string? IpAddress { get; set; }
}
