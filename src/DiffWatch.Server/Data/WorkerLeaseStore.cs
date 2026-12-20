using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DiffWatch.Server.Data;

// atomic Postgres lease claims for concurrent check and alert workers
public interface IWorkerLeaseStore
{
    Task<Guid?> ClaimNextDueWatchAsync(
        string workerId,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task<Guid?> ClaimNextDueAlertAsync(
        TimeSpan lockDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);
}

// uses FOR UPDATE SKIP LOCKED so concurrent workers never claim the same row
public sealed class WorkerLeaseStore(IDbContextFactory<DiffWatchDbContext> dbFactory) : IWorkerLeaseStore
{
    // claims the next due or manually triggered watch whose lease is free or expired
    private const string ClaimWatchSql = """
        UPDATE watches
        SET locked_by = @workerId,
            lease_expires_at = @leaseExpiresAt
        WHERE id = (
            SELECT id
            FROM watches
            WHERE ((enabled = TRUE AND next_run_at <= @now) OR manual_trigger_requested_at IS NOT NULL)
              AND (lease_expires_at IS NULL OR lease_expires_at <= @now)
            ORDER BY CASE WHEN manual_trigger_requested_at IS NOT NULL THEN 0 ELSE 1 END,
                     COALESCE(manual_trigger_requested_at, next_run_at) ASC
            FOR UPDATE SKIP LOCKED
            LIMIT 1
        )
        RETURNING id;
        """;

    // claims the next pending alert due for delivery and bumps its attempt count
    private const string ClaimAlertSql = """
        UPDATE alert_deliveries
        SET attempt_count = attempt_count + 1,
            next_attempt_at = @nextAttemptAt
        WHERE id = (
            SELECT id
            FROM alert_deliveries
            WHERE status = 'pending'
              AND next_attempt_at <= @now
            ORDER BY next_attempt_at ASC
            FOR UPDATE SKIP LOCKED
            LIMIT 1
        )
        RETURNING id;
        """;

    // locks and returns the next watch ID ready to check, or null if none are due
    public async Task<Guid?> ClaimNextDueWatchAsync(
        string workerId,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = ClaimWatchSql;
        command.Parameters.Add(new NpgsqlParameter("workerId", workerId));
        command.Parameters.Add(new NpgsqlParameter("leaseExpiresAt", now.Add(leaseDuration)));
        command.Parameters.Add(new NpgsqlParameter("now", now));

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is Guid id ? id : null;
    }

    // locks and returns the next pending alert ID ready to send, or null if none are due
    public async Task<Guid?> ClaimNextDueAlertAsync(
        TimeSpan lockDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = ClaimAlertSql;
        command.Parameters.Add(new NpgsqlParameter("nextAttemptAt", now.Add(lockDuration)));
        command.Parameters.Add(new NpgsqlParameter("now", now));

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is Guid id ? id : null;
    }
}
