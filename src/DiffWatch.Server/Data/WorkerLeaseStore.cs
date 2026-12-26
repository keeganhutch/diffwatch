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
    public Task<Guid?> ClaimNextDueWatchAsync(
        string workerId,
        TimeSpan leaseDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);

        NpgsqlParameter[] parameters =
        [
            new NpgsqlParameter("workerId", workerId),
            new NpgsqlParameter("leaseExpiresAt", now.Add(leaseDuration)),
            new NpgsqlParameter("now", now)
        ];

        return ExecuteClaimScalarAsync(ClaimWatchSql, parameters, cancellationToken);
    }

    // locks and returns the next pending alert ID ready to send, or null if none are due
    public Task<Guid?> ClaimNextDueAlertAsync(
        TimeSpan lockDuration,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        NpgsqlParameter[] parameters =
        [
            new NpgsqlParameter("nextAttemptAt", now.Add(lockDuration)),
            new NpgsqlParameter("now", now)
        ];

        return ExecuteClaimScalarAsync(ClaimAlertSql, parameters, cancellationToken);
    }

    // runs a single parameterized claim query and returns the claimed row ID (or null)
    private async Task<Guid?> ExecuteClaimScalarAsync(
        string sql,
        NpgsqlParameter[] parameters,
        CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var connection = db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(parameter);
        }

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is Guid id ? id : null;
    }
}
