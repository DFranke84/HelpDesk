using System.Security.Claims;
using HelpDesk.Models;
using HelpDesk.Models.Data;
using Microsoft.EntityFrameworkCore;

namespace HelpDesk.Web.Services;

/// <summary>Result of checking a signed-in principal against the database.</summary>
/// <param name="IsValid">False when the session must end.</param>
/// <param name="Role">The role the account has right now (own role or an Admin Windows group).</param>
public readonly record struct SessionCheck(bool IsValid, UserRole Role)
{
    /// <summary>The session must end.</summary>
    public static readonly SessionCheck Invalid = new(false, UserRole.User);
}

/// <summary>
/// The one place that decides whether a session is still good. Used for every HTTP request (cookie check),
/// for pages that stay open (circuit re-check) and before each administrator save.
/// </summary>
public sealed class SessionChecker
{
    private readonly IDbContextFactory<HelpDeskDbContext> _factory;
    private readonly SessionRevocationStore _revoked;

    /// <summary>
    /// Create session checker.
    /// </summary>
    /// <param name="factory">Help Desk context factory.</param>
    /// <param name="revoked">Sessions ended by logout <see cref="SessionRevocationStore"/>.</param>
    public SessionChecker(IDbContextFactory<HelpDeskDbContext> factory, SessionRevocationStore revoked)
    {
        _factory = factory;
        _revoked = revoked;
    }

    /// <summary>
    /// Check that the session was not logged out, the account is active, and the password has not changed since sign-in.
    /// </summary>
    /// <param name="principal">Signed-in principal.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<SessionCheck> CheckAsync(ClaimsPrincipal? principal, CancellationToken ct = default)
    {
        if (principal?.Identity?.IsAuthenticated != true
            || !int.TryParse(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var userId))
            return SessionCheck.Invalid;

        var sessionId = principal.FindFirst(AuthClaims.SessionId)?.Value;
        if (!string.IsNullOrEmpty(sessionId) && _revoked.IsRevoked(sessionId))
            return SessionCheck.Invalid;

        var groupIds = DeskGroupAccessResolver.GetWindowsMappedGroupUserIdsFromClaims(principal);

        await using var db = await _factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var accounts = await db.Users.AsNoTracking()
            .Where(u => u.IsActive && (u.Id == userId || groupIds.Contains(u.Id)))
            .Select(u => new { u.Id, u.Role, u.UserType, u.PasswordHash })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var own = accounts.Find(a => a.Id == userId);
        if (own is null)
            return SessionCheck.Invalid;

        // Changing or resetting a password changes the stamp, which ends every session opened before it.
        if (principal.FindFirst(AuthClaims.PasswordStamp)?.Value != CookieAuthClaims.PasswordStamp(own.PasswordHash))
            return SessionCheck.Invalid;

        // Same rule as sign-in: highest of the account's own role and its Windows-mapped group rows.
        var isAdmin = own.Role == UserRole.Admin
            || accounts.Exists(a => a.Id != userId && a.UserType == UserType.Group && a.Role == UserRole.Admin);
        return new SessionCheck(true, isAdmin ? UserRole.Admin : UserRole.User);
    }
}
