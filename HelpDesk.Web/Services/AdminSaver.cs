using HelpDesk.Models;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.JSInterop;

namespace HelpDesk.Web.Services;

/// <summary>
/// Saves changes made on the administration screens: confirms the person is still an administrator,
/// saves, and explains any failure to the user.
/// </summary>
public sealed class AdminSaver
{
    private readonly AuthenticationStateProvider _auth;
    private readonly SessionChecker _sessions;
    private readonly IJSRuntime _js;
    private readonly ILogger<AdminSaver> _logger;

    /// <summary>
    /// Create administrator save helper.
    /// </summary>
    public AdminSaver(AuthenticationStateProvider auth, SessionChecker sessions, IJSRuntime js, ILogger<AdminSaver> logger)
    {
        _auth = auth;
        _sessions = sessions;
        _js = js;
        _logger = logger;
    }

    /// <summary>
    /// True when the signed-in user is an administrator right now. A page can stay open long after the person was
    /// demoted or deactivated, so the page having loaded proves nothing. Shows a message when the answer is no.
    /// </summary>
    public async Task<bool> EnsureAdminAsync(CancellationToken ct = default)
    {
        var state = await _auth.GetAuthenticationStateAsync();
        var check = await _sessions.CheckAsync(state.User, ct);
        if (check is { IsValid: true, Role: UserRole.Admin })
            return true;

        await ShowAsync("Not allowed", "You are no longer signed in as an administrator, so nothing was saved. Reload the page to continue.");
        return false;
    }

    /// <summary>
    /// Save the context. Returns false, after telling the user why, when nothing was saved.
    /// </summary>
    /// <param name="db">Context holding the changes.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<bool> TrySaveAsync(DbContext db, CancellationToken ct = default)
    {
        if (!await EnsureAdminAsync(ct))
            return false;

        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _logger.LogWarning(ex, "Save refused: the record was changed or deleted by someone else.");
            await ShowAsync("Changed by someone else",
                "Someone else changed or deleted this record while you had it open, so your changes were not saved. Close the editor and open it again to see the current values.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Saving changes failed");
            await ShowAsync("Operation failed",
                "The operation could not be completed. Please try again or contact an administrator if the problem persists.");
        }

        return false;
    }

    private async Task ShowAsync(string title, string text)
    {
        try
        {
            await _js.InvokeVoidAsync("helpdeskDiag.showText", title, text);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            // The browser is gone; there is nobody to tell.
        }
    }
}
