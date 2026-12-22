using HelpDesk.Models;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace HelpDesk.Web.Services;

/// <summary>
/// Supplies the signed-in user to pages and re-checks the account while a page stays open.
/// An open Blazor page makes no further page requests, so without this a deactivated or demoted user
/// would keep working in it until they reloaded.
/// </summary>
public sealed class CircuitAuthenticationStateProvider : RevalidatingServerAuthenticationStateProvider
{
    private readonly IServiceScopeFactory _scopes;

    /// <summary>
    /// Create the provider.
    /// </summary>
    public CircuitAuthenticationStateProvider(ILoggerFactory loggerFactory, IServiceScopeFactory scopes, IConfiguration configuration)
        : base(loggerFactory)
    {
        _scopes = scopes;
        RevalidationInterval = TimeSpan.FromSeconds(Math.Max(5, configuration.GetValue("App:OpenPageRecheckSeconds", 60)));
    }

    /// <inheritdoc />
    protected override TimeSpan RevalidationInterval { get; }

    /// <summary>False signs the open page out; the user then sees the sign-in panel.</summary>
    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState authenticationState, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var check = await scope.ServiceProvider.GetRequiredService<SessionChecker>()
            .CheckAsync(authenticationState.User, cancellationToken);

        // A changed role also ends the open page: it was drawn for the old role. Reloading picks up the new one.
        return check.IsValid && authenticationState.User.IsInRole(nameof(UserRole.Admin)) == (check.Role == UserRole.Admin);
    }
}
