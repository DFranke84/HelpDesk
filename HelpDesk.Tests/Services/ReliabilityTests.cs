using System.Diagnostics;
using System.Text.Json;
using Bunit;
using HelpDesk.Models;
using HelpDesk.Tests.Infrastructure;
using HelpDesk.Tests.Security;
using HelpDesk.Web.Components.Pages.Admin;
using HelpDesk.Web.Configuration;
using HelpDesk.Web.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static HelpDesk.Tests.Infrastructure.AppFixture;

namespace HelpDesk.Tests.Services;

/// <summary>Saving, auditing, clean-up and mail settings.</summary>
[Collection(AppCollection.Name)]
public sealed class ReliabilityTests
{
    private readonly AppFixture _fx;

    public ReliabilityTests(AppFixture fx) => _fx = fx;

    [Fact]
    public async Task Sign_in_takes_as_long_for_an_unknown_login_as_for_a_wrong_password()
    {
        var c = _fx.NewClient();
        await LoginRequestAsync(c, Unique("WARM"), "wrong");

        async Task<double> MedianAsync(bool exists)
        {
            var times = new List<double>();
            for (var i = 0; i < 9; i++)
            {
                var login = Unique("TIME");
                if (exists) await _fx.AddUserAsync(login);
                var sw = Stopwatch.StartNew();
                await LoginRequestAsync(c, login, "wrong");
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            return times[4];
        }

        var known = await MedianAsync(true);
        var unknown = await MedianAsync(false);
        Assert.True(unknown > known / 3, $"Unknown login answered in {unknown:F1} ms, a real one in {known:F1} ms.");
    }

    [Fact]
    public async Task A_change_is_not_saved_when_its_history_cannot_be_saved()
    {
        var name = Unique("NOAUDIT");
        await using (var db = _fx.NewDb(new FixedUser { UserId = 99999999 })) // no such user: the history row is refused
        {
            db.Groups.Add(new DeskGroup { Name = name, CreatedAt = DateTime.UtcNow });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        await using var check = _fx.NewDb();
        Assert.False(await check.Groups.AnyAsync(g => g.Name == name));
    }

    [Fact]
    public async Task Synchronous_saves_are_audited_too_and_join_an_open_transaction()
    {
        var name = Unique("SYNC");
        await using (var db = _fx.NewDb())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            db.Groups.Add(new DeskGroup { Name = name, CreatedAt = DateTime.UtcNow });
            Assert.Equal(1, db.SaveChanges());
            await tx.CommitAsync();
        }

        await using var check = _fx.NewDb();
        var id = (await check.Groups.SingleAsync(g => g.Name == name)).Id.ToString();
        Assert.Equal(1, await check.EntityChangeHistories.CountAsync(h => h.EntityType == TrackedEntityType.DeskGroup && h.EntityId == id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_edit_does_not_overwrite_a_change_someone_else_made_meanwhile(bool changedMeanwhile)
    {
        var (_, group, _) = await _fx.AddAppAsync();
        using var ctx = ClickThroughRegressionTests.AdminContext(_fx);
        var cut = ctx.RenderComponent<AdminGroups>();
        await cut.InvokeAsync(() => cut.Instance.OpenEdit(group.Id));

        if (changedMeanwhile)
        {
            await using var other = _fx.NewDb();
            (await other.Groups.SingleAsync(g => g.Id == group.Id)).Description = "theirs";
            await other.SaveChangesAsync();
        }

        cut.FindAll("div.hd-modal input.hd-input")[1].Change("mine");
        await cut.FindAll("div.hd-modal-actions button").First(b => b.TextContent == "Save").ClickAsync(new MouseEventArgs());

        await using var db = _fx.NewDb();
        Assert.Equal(changedMeanwhile ? "theirs" : "mine", (await db.Groups.SingleAsync(g => g.Id == group.Id)).Description);
    }

    [Fact]
    public async Task Users_applications_and_pages_refuse_a_stale_edit_as_well()
    {
        var (app, _, page) = await _fx.AddAppAsync();
        var user = await _fx.AddUserAsync(Unique());

        async Task SaveStaleAsync<T>(Func<T, Task> open, Func<Task> meanwhile) where T : Microsoft.AspNetCore.Components.ComponentBase
        {
            using var ctx = ClickThroughRegressionTests.AdminContext(_fx);
            var cut = ctx.RenderComponent<T>();
            await cut.InvokeAsync(() => open(cut.Instance));
            await meanwhile();
            await cut.FindAll("div.hd-modal-actions button").First(b => b.TextContent == "Save").ClickAsync(new MouseEventArgs());
        }

        await using var db = _fx.NewDb();
        await SaveStaleAsync<AdminUsers>(c => c.OpenEdit(user.Id), async () => { (await db.Users.SingleAsync(x => x.Id == user.Id)).FirstName = "theirs"; await db.SaveChangesAsync(); });
        await SaveStaleAsync<AdminApplications>(c => c.OpenEdit(app.Id), async () => { (await db.Applications.SingleAsync(x => x.Id == app.Id)).Description = "theirs"; await db.SaveChangesAsync(); });
        await SaveStaleAsync<AdminPages>(c => c.OpenEdit(page.Id), async () => { (await db.Pages.SingleAsync(x => x.Id == page.Id)).DisplayOrder = 77; await db.SaveChangesAsync(); });

        await using var check = _fx.NewDb();
        Assert.Equal("theirs", (await check.Users.SingleAsync(x => x.Id == user.Id)).FirstName);
        Assert.Equal("theirs", (await check.Applications.SingleAsync(x => x.Id == app.Id)).Description);
        Assert.Equal(77, (await check.Pages.SingleAsync(x => x.Id == page.Id)).DisplayOrder);
    }

    [Fact]
    public async Task Permissions_screen_lists_a_page_once_even_when_two_groups_lead_to_it()
    {
        var (app, group, page) = await _fx.AddAppAsync();
        var (_, second, _) = await _fx.AddAppAsync();
        var user = await _fx.AddUserAsync(Unique());
        await _fx.AddToGroupAsync(user.Id, group.Id);
        await _fx.AddToGroupAsync(user.Id, second.Id);
        await using (var db = _fx.NewDb())
        {
            db.DeskApplicationGroups.Add(new DeskApplicationGroup { DeskApplicationId = app.Id, DeskGroupId = second.Id });
            await db.SaveChangesAsync();
        }

        using var ctx = ClickThroughRegressionTests.AdminContext(_fx);
        ctx.Services.AddSingleton<IPagePermissionService>(new PagePermissionService(new TestDbFactory(_fx.HelpDeskCs), Principals.Accessor(null)));
        ctx.Services.AddSingleton<IMenuService>(new MenuService(new TestDbFactory(_fx.HelpDeskCs), Principals.Accessor(null)));
        var cut = ctx.RenderComponent<AdminUserPagePermissions>();
        cut.WaitForState(() => cut.FindAll("table tbody tr").Count > 0, TimeSpan.FromSeconds(10));

        Assert.Single(cut.FindAll("table tbody tr"), r => r.TextContent.Contains(user.LoginId) && r.TextContent.Contains(page.Name));
    }

    [Theory]
    [InlineData(90, 0)]
    [InlineData(0, 30)]
    public async Task Clean_up_removes_only_what_is_past_its_keep_time(int logDays, int historyDays)
    {
        var mark = Unique("RET");
        var user = await _fx.AddUserAsync(Unique());
        await using (var db = _fx.NewDb())
        {
            foreach (var days in new[] { 200, 1 })
            {
                var at = DateTime.UtcNow.AddDays(-days);
                db.NLogEntries.Add(new NLogEntry { Logged = at, Message = mark, MachineName = "T", Level = "Info" });
                db.EntityChangeHistories.Add(new EntityChangeHistory { EntityType = mark, EntityId = "1", Action = EntityChangeAction.Insert, ChangedAt = at });
                db.PasswordResetTokens.Add(new PasswordResetToken { UserId = user.Id, TokenHash = mark + days, CreatedAt = at, ExpiresAt = at });
            }
            await db.SaveChangesAsync();
        }

        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["App:LogRetentionDays"] = logDays.ToString(),
            ["App:ChangeHistoryRetentionDays"] = historyDays.ToString()
        }).Build();
        await new DataRetentionService(_fx.Factory.Services.GetRequiredService<IServiceScopeFactory>(), settings, NullLogger<DataRetentionService>.Instance).CleanUpAsync();

        await using var check = _fx.NewDb();
        Assert.Equal(logDays > 0 ? 1 : 2, await check.NLogEntries.CountAsync(x => x.Message == mark));
        Assert.Equal(historyDays > 0 ? 1 : 2, await check.EntityChangeHistories.CountAsync(x => x.EntityType == mark));
        Assert.Equal(1, await check.PasswordResetTokens.CountAsync(x => x.UserId == user.Id));
    }

    [Theory]
    [InlineData("Standard", "std.example.com")]
    [InlineData("Direct", "direct.example.com")]
    public void Alert_mail_uses_the_mail_server_selected_by_smtp_mode(string mode, string expected)
    {
        // The NLog mail targets read the merged "Smtp:*" keys, which follow Smtp:Mode, like password-reset mail does.
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "HelpDesk.Web", "appsettings.json"));
        Assert.DoesNotContain("item=Smtp.Direct.", text);
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        foreach (var target in new[] { "alertMail", "normalMail" })
            Assert.Equal("${configsetting:item=Smtp.Host}",
                doc.RootElement.GetProperty("NLog").GetProperty("targets").GetProperty(target).GetProperty("target").GetProperty("smtpServer").GetString());

        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Smtp:Mode"] = mode, ["Smtp:Standard:Host"] = "std.example.com", ["Smtp:Direct:Host"] = "direct.example.com"
        });
        config.AddInMemoryCollection(SmtpActiveProfile.GetMergedEntries(config));
        Assert.Equal(expected, config["Smtp:Host"]);
    }
}
