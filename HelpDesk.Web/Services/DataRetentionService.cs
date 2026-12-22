using HelpDesk.Models.Data;
using Microsoft.EntityFrameworkCore;

namespace HelpDesk.Web.Services;

/// <summary>
/// Once a day, removes log entries and used-up password reset tokens that are past their keep time.
/// The audit trail is kept forever unless a limit is set for it.
/// </summary>
public sealed class DataRetentionService : BackgroundService
{
    private const int BatchSize = 5000;
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _configuration;
    private readonly ILogger<DataRetentionService> _logger;

    /// <summary>
    /// Create the clean-up service.
    /// </summary>
    public DataRetentionService(IServiceScopeFactory scopes, IConfiguration configuration, ILogger<DataRetentionService> logger)
    {
        _scopes = scopes;
        _configuration = configuration;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try
                {
                    await CleanUpAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Try again tomorrow; a failed clean-up must never stop the application.
                    _logger.LogError(ex, "Data clean-up failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Application is shutting down.
        }
    }

    /// <summary>
    /// Remove everything that is past its keep time. A keep time of 0 days means "keep forever".
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task CleanUpAsync(CancellationToken ct = default)
    {
        var logDays = _configuration.GetValue("App:LogRetentionDays", 90);
        var historyDays = _configuration.GetValue("App:ChangeHistoryRetentionDays", 0);
        var now = DateTime.UtcNow;

        await using var scope = _scopes.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<HelpDeskDbContext>>()
            .CreateDbContextAsync(ct).ConfigureAwait(false);

        var logs = 0;
        if (logDays > 0)
        {
            var before = now.AddDays(-logDays);
            logs = await DeleteInBatchesAsync(db.NLogEntries.Where(x => x.Logged < before).OrderBy(x => x.Id), ct).ConfigureAwait(false);
        }

        var history = 0;
        if (historyDays > 0)
        {
            var before = now.AddDays(-historyDays);
            history = await DeleteInBatchesAsync(db.EntityChangeHistories.Where(x => x.ChangedAt < before).OrderBy(x => x.Id), ct).ConfigureAwait(false);
        }

        var tokensBefore = now.AddDays(-7);
        var tokens = await DeleteInBatchesAsync(db.PasswordResetTokens.Where(x => x.ExpiresAt < tokensBefore).OrderBy(x => x.Id), ct).ConfigureAwait(false);

        if (logs + history + tokens > 0)
            _logger.LogInformation("Data clean-up removed {Logs} log entries, {History} history entries and {Tokens} expired reset tokens", logs, history, tokens);
    }

    /// <summary>Small batches keep locks short, so a large first clean-up does not hold up people signing in.</summary>
    private static async Task<int> DeleteInBatchesAsync<T>(IQueryable<T> rows, CancellationToken ct) where T : class
    {
        var total = 0;
        int removed;
        do
        {
            removed = await rows.Take(BatchSize).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            total += removed;
        }
        while (removed == BatchSize);

        return total;
    }
}
