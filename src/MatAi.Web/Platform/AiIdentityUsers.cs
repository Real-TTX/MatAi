using System.Globalization;
using MatAi.Core.Activity;
using MatAi.Core.Entities;
using MatAi.Core.Users;
using MatAi.Web.Infrastructure;
using MatPlatform;

namespace MatAi.Web.Platform;

/// <summary>
/// MatAi's side of the sign-in through MatIdentity (MatPlatform <see cref="IMatIdentityUsers"/>): the person is found by <c>sub</c>, else created; the claim
/// <c>role</c> (<c>admin</c>, <c>user</c>) decides the role when it is there. An account with the same address is NOT linked by the address (anyone could have typed
/// it): the answer is <see cref="MatIdentitySignInResult.LinkRequired"/>, and the sign-in page links it after its password (<see cref="MatIdentityPendingLink"/>).
/// The session keeps the ID token (for the sign-out there) and the <c>sid</c>: a back-channel logout (<see cref="IMatIdentitySessions"/>) deletes the sessions it
/// names, so their next request is signed out.
/// </summary>
public sealed class AiIdentityUsers(UserService users, SessionService sessions, ActivityService activity) : IMatIdentityUsers, IMatIdentitySessions
{
    public async Task<MatIdentitySignInResult> SignInAsync(MatIdentityPerson person, HttpContext http, CancellationToken ct)
    {
        var result = await users.SignInExternalAsync(ToPerson(person.Subject, person.Email, person.Name, person.PreferredUserName, person.Role), ct);
        if (result.Refused)
        {
            return MatIdentitySignInResult.Refused(result.Error!);
        }

        if (result.LinkUserId is { } link)
        {
            return MatIdentitySignInResult.LinkRequired(link.ToString(CultureInfo.InvariantCulture));
        }

        var user = result.User!;
        await SignInFlow.SignInAsync(http, user, person.IdToken, person.SessionId);
        await activity.WriteAsync(ActivityKind.SignIn, user.Username, "Through MatIdentity", http.Connection.RemoteIpAddress?.ToString(), ct);
        return MatIdentitySignInResult.Success();
    }

    public async Task EndSessionsAsync(string? subject, string? sessionId, CancellationToken ct)
    {
        foreach (var ended in await sessions.EndIdentitySessionsAsync(subject, sessionId, ct))
        {
            await activity.WriteAsync(ActivityKind.SignOut, ended.Username, $"MatIdentity ended {ended.Count} session(s)" + (sessionId is null ? " (everywhere)" : string.Empty), ct: ct);
        }
    }

    public static ExternalPerson ToPerson(string subject, string? email, string? name, string? preferredUserName, string? role)
        => new(subject, email, name, preferredUserName, role);

    /// <summary>The pending link of the sign-in page as the person it stands for.</summary>
    public static ExternalPerson ToPerson(MatIdentityPendingLink link) => new(link.Subject, link.Email, link.Name, link.PreferredUserName, link.Role);
}
