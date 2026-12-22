using System.Net;
using Bunit;
using HelpDesk.Models;
using HelpDesk.Tests.Infrastructure;
using HelpDesk.Tests.Services;
using HelpDesk.Web.Components.Pages.Admin;
using HelpDesk.Web.Data;
using HelpDesk.Web.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static HelpDesk.Tests.Infrastructure.AppFixture;

namespace HelpDesk.Tests.Security;

/// <summary>Access must end when it is taken away: other sessions, pages left open, deactivated pages and applications.</summary>
[Collection(AppCollection.Name)]
[Trait(Category.Name, Category.Security)]
public sealed class SessionAndDeactivationTests
{
    private readonly AppFixture _fx;

    public SessionAndDeactivationTests(AppFixture fx) => _fx = fx;

    private async Task ChangeAsync(int userId, Action<User> change)
    {
        await using var db = _fx.NewDb();
        change(await db.Users.SingleAsync(u => u.Id == userId));
        await db.SaveChangesAsync();
    }

    private static Task<HttpResponseMessage> PingAsync(HttpClient c) => PostJsonAsync(c, "/api/account/session/ping", new { });

    // ── password changes ────────────────────────────────────────────

    [Fact]
    public async Task Changing_the_password_ends_other_sessions_but_keeps_this_one()
    {
        var login = Unique("PWS");
        await _fx.AddUserAsync(login);
        var other = await _fx.LoginAsync(login);
        var mine = await _fx.LoginAsync(login);

        var r = await PostJsonAsync(mine, "/api/account/set-password", new { currentPassword = Pw, newPassword = "Brand#New2026" });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        UseCookie(mine, AuthCookie(r)!);

        Assert.True(IsDenied(await PingAsync(other)), "A session opened before the password change still works.");
        Assert.Equal(HttpStatusCode.OK, (await PingAsync(mine)).StatusCode);
    }

    [Fact]
    public async Task Resetting_the_password_by_email_link_ends_existing_sessions()
    {
        var login = Unique("PWS");
        var email = login.ToLowerInvariant() + "@test.local";
        await _fx.AddUserAsync(login, email: email);
        var old = await _fx.LoginAsync(login);

        await PostJsonAsync(_fx.NewClient(), "/api/account/request-password-reset-by-login", new { loginId = login });
        var token = FakeEmailSender.ExtractToken(Assert.Single(_fx.Email.To(email)).Body);
        await PostJsonAsync(_fx.NewClient(), "/api/account/reset-password", new { token, newPassword = "Brand#New2026" });

        Assert.True(IsDenied(await PingAsync(old)));
    }

    // ── pages left open ─────────────────────────────────────────────

    private async Task<bool> OpenPageStillSignedInAsync(User signedInAs, Func<Task> afterwards)
    {
        // The real provider the running app uses, asked the question it asks itself on its timer.
        using var scope = _fx.Factory.Services.CreateScope();
        var provider = Assert.IsType<CircuitAuthenticationStateProvider>(scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>());
        var ask = typeof(RevalidatingServerAuthenticationStateProvider)
            .GetMethod("ValidateAuthenticationStateAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var state = new AuthenticationState(Principals.SignedIn(signedInAs));
        Task<bool> Ask() => (Task<bool>)ask.Invoke(provider, new object[] { state, CancellationToken.None })!;

        Assert.True(await Ask());
        await afterwards();
        return await Ask();
    }

    [Fact]
    public async Task An_open_page_is_signed_out_when_the_account_is_deactivated()
    {
        var u = await _fx.AddUserAsync(Unique());
        Assert.False(await OpenPageStillSignedInAsync(u, () => ChangeAsync(u.Id, x => x.IsActive = false)));
    }

    [Fact]
    public async Task An_open_page_is_signed_out_when_an_admin_is_demoted()
    {
        var u = await _fx.AddUserAsync(Unique(), UserRole.Admin);
        Assert.False(await OpenPageStillSignedInAsync(u, () => ChangeAsync(u.Id, x => x.Role = UserRole.User)));
    }

    [Fact]
    public async Task An_open_page_stays_signed_in_when_nothing_relevant_changed()
    {
        var u = await _fx.AddUserAsync(Unique());
        Assert.True(await OpenPageStillSignedInAsync(u, () => ChangeAsync(u.Id, x => x.FirstName = "Renamed")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Someone_who_is_no_longer_an_active_admin_cannot_save_from_an_open_admin_page(bool deactivate)
    {
        var exAdmin = await _fx.AddUserAsync(Unique(), UserRole.Admin);
        var (_, group, _) = await _fx.AddAppAsync();
        using var ctx = ClickThroughRegressionTests.AdminContext(_fx);
        ctx.Services.AddSingleton<AuthenticationStateProvider>(
            new ClickThroughRegressionTests.FixedAuthState(Principals.SignedIn(exAdmin)));
        var cut = ctx.RenderComponent<AdminGroups>(); // opened while still an administrator

        await ChangeAsync(exAdmin.Id, x => { if (deactivate) x.IsActive = false; else x.Role = UserRole.User; });

        await cut.InvokeAsync(() => cut.Instance.PromptDelete(group.Id));
        var name = Unique("NEWGRP");
        await cut.Find("button.hd-btn.primary").ClickAsync(new MouseEventArgs());
        cut.Find("div.hd-modal input.hd-input").Input(name);
        await cut.FindAll("div.hd-modal-actions button").First(b => b.TextContent == "Save").ClickAsync(new MouseEventArgs());

        await using var db = _fx.NewDb();
        Assert.True(await db.Groups.AnyAsync(g => g.Id == group.Id), "A former administrator deleted a group.");
        Assert.False(await db.Groups.AnyAsync(g => g.Name == name), "A former administrator created a group.");
    }

    // ── deactivation ────────────────────────────────────────────────

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Deactivating_a_page_or_its_application_blocks_members_and_strangers(bool appActive, bool pageActive)
    {
        var (app, group, page) = await _fx.AddAppAsync(appActive: appActive, pageActive: pageActive);
        var member = await _fx.AddUserAsync(Unique());
        await _fx.AddToGroupAsync(member.Id, group.Id);
        await _fx.SetPermAsync(member.Id, page.Id, true, true, true, true);
        var stranger = await _fx.AddUserAsync(Unique());

        foreach (var u in new[] { member, stranger })
        {
            var http = Principals.Accessor(Principals.For(u.Id));
            var menu = new MenuService(new TestDbFactory(_fx.HelpDeskCs), http);
            Assert.False(await menu.CanAccessCatalogRoutePathAsync(page.Route!, u.Id, false));
            Assert.Empty(await menu.GetAccessiblePagesAsync(app.Id, u.Id, false));

            var perms = new PagePermissionService(new TestDbFactory(_fx.HelpDeskCs), http);
            Assert.False((await perms.GetUserPagePermissionsAsync(u.Id, page.Id)).CanRead);
            Assert.False((await perms.GetUserPagePermissionsAsync(u.Id, new[] { page.Id }))[page.Id].CanRead);
        }
    }

    [Fact]
    public async Task A_deactivated_user_or_windows_group_has_no_page_rights()
    {
        var (_, group, page) = await _fx.AddAppAsync();
        var user = await _fx.AddUserAsync(Unique(), active: false);
        await _fx.AddToGroupAsync(user.Id, group.Id);
        await _fx.SetPermAsync(user.Id, page.Id, true, true, true, true);

        var person = await _fx.AddUserAsync(Unique());
        var offGroup = await _fx.AddUserAsync(Unique("WG"), type: UserType.Group, role: UserRole.Admin, active: false);

        var svc = new PagePermissionService(new TestDbFactory(_fx.HelpDeskCs), Principals.Accessor(null));
        Assert.False((await svc.GetPermissionsAsync(Principals.For(user.Id), page.Id)).CanRead);
        Assert.False((await svc.GetPermissionsAsync(Principals.For(person.Id, UserRole.User, offGroup.Id), page.Id)).CanRead);
    }

    // ── start-up ────────────────────────────────────────────────────

    [Fact]
    public async Task Restarting_does_not_undo_an_administrators_changes_to_the_books_application()
    {
        async Task SetActiveAsync(bool active)
        {
            await using var db = _fx.NewDb();
            (await db.Applications.SingleAsync(a => a.Name == "BookCollection")).IsActive = active;
            await db.SaveChangesAsync();
        }

        await SetActiveAsync(false);
        try
        {
            await DbInitializer.MigrateAsync(_fx.Factory.Services);
            await using var db = _fx.NewDb();
            Assert.False((await db.Applications.SingleAsync(a => a.Name == "BookCollection")).IsActive);
        }
        finally
        {
            await SetActiveAsync(true);
        }
    }
}
