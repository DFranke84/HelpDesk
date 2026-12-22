using HelpDesk.Models;
using HelpDesk.Models.Data;
using HelpDesk.Web.Services;
using HelpDesk.Web.Validation;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HelpDesk.Web.Data;

/// <summary>
/// Startup database initialization: applies EF migrations, seeds catalog data for BOOKS, and ensures a single initial admin exists when the database has no users.
/// Runs only when configuration <c>App:DbInit</c> is <c>true</c>.
/// Called from <c>Program.cs</c> after the host is built: <c>await DbInitializer.MigrateAsync(app.Services);</c>
/// </summary>
public static class DbInitializer
{
    /// <summary>
    /// Apply migrations, ensure BOOKS catalog links, and seed an initial admin when the database has no users.
    /// </summary>
    /// <param name="services">Root service provider <see cref="IServiceProvider"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when migration and optional seeding finish.</returns>
    public static async Task MigrateAsync(IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>()
            .CreateLogger(typeof(DbInitializer).FullName!);

        if (!config.GetValue("App:DbInit", false))
        {
            logger.LogInformation("Database initialization skipped (App:DbInit is not true).");
            return;
        }

        var db = scope.ServiceProvider.GetRequiredService<HelpDeskDbContext>();
        var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher<User>>();

        try
        {
            await db.Database.MigrateAsync(ct).ConfigureAwait(false);


            // First run only. Later starts must not undo what administrators have changed or removed.
            if (await db.Users.AnyAsync(ct).ConfigureAwait(false))
                return;

            await SeedBooksCatalogAsync(db, ct).ConfigureAwait(false);

            var rawLogin = config["App:InitialAdminLoginId"] ?? config["App:InitialAdminUserName"] ?? "ADMIN";
            var loginId = AdminNameValidation.NormalizeLoginId(rawLogin);
            var password = config["App:InitialAdminPassword"] ?? "ChangeMe!123";
            var email = string.IsNullOrWhiteSpace(config["App:InitialAdminEmail"])
                ? "admin@localhost"
                : config["App:InitialAdminEmail"]!.Trim();

            var admin = new User
            {
                LoginId = loginId,
                // Names are required when a user is edited, so the seeded account must have them too.
                FirstName = "System",
                LastName = "Administrator",
                Email = email,
                Role = UserRole.Admin,
                IsActive = true,
                MustChangePassword = true,
                CreatedAt = DateTime.UtcNow
            };
            admin.PasswordHash = hasher.HashPassword(admin, password);
            db.Users.Add(admin);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Database initialization failed");
            throw;
        }
    }

    /// <summary>
    /// Adds the Books sample module to an empty catalog: its group, application, page and the link between them.
    /// </summary>
    private static async Task SeedBooksCatalogAsync(HelpDeskDbContext db, CancellationToken ct)
    {
        if (await db.Applications.AnyAsync(ct).ConfigureAwait(false) || await db.Groups.AnyAsync(ct).ConfigureAwait(false))
            return;

        var now = DateTime.UtcNow;
        var group = new DeskGroup
        {
            Name = "Books",
            Description = "Access to the Books application and its pages.",
            CreatedAt = now
        };
        var app = new DeskApplication
        {
            Name = "BookCollection",
            Description = "Books library data (Books SQL database).",
            UsesExternalDatabase = true,
            ExternalConnectionStringName = "Books",
            IsActive = true,
            CreatedAt = now
        };
        db.DeskApplicationGroups.Add(new DeskApplicationGroup { DeskApplication = app, DeskGroup = group });
        db.Pages.Add(new DeskPage
        {
            Name = "Books",
            Route = BooksAccess.BooksRoute,
            DisplayOrder = 10,
            IsActive = true,
            DeskApplication = app,
            CreatedAt = now
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }
}
