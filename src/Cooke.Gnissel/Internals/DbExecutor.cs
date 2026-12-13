using System.Data.Common;

namespace Cooke.Gnissel.Internals;

/// <summary>
/// Single place where statements are sent to the database. When session variables are configured the
/// statement is sent as a batch with the variables statement first. A batch outside an explicit transaction
/// runs in an implicit transaction, so transaction-local settings apply to the statement and can never leak
/// to another user of a pooled connection.
/// </summary>
internal static class DbExecutor
{
    public static async ValueTask<ReaderLease> ExecuteReaderAsync(
        DbOptions options,
        RenderedSql sql,
        CancellationToken cancellationToken
    )
    {
        var sessionSql = options.RenderSessionVariables();
        if (sessionSql is null)
        {
            var cmd = CreateCommand(options);
            try
            {
                cmd.CommandText = sql.CommandText;
                AddParameters(cmd.Parameters, sql.Parameters);
                var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                return new ReaderLease(reader, cmd, null);
            }
            catch
            {
                await DisposeAsync(cmd).ConfigureAwait(false);
                throw;
            }
        }

        var batch = CreateBatch(options);
        try
        {
            AddBatchCommand(batch, sessionSql);
            AddBatchCommand(batch, sql);
            var reader = await batch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Skip the result of the session variables statement
                if (!await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException(
                        "Expected a result set after the session variables statement."
                    );
                }
            }
            catch
            {
                await reader.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            return new ReaderLease(reader, null, batch);
        }
        catch
        {
            await DisposeAsync(batch).ConfigureAwait(false);
            throw;
        }
    }

    public static async ValueTask<int> ExecuteNonQueryAsync(
        DbOptions options,
        RenderedSql sql,
        CancellationToken cancellationToken
    )
    {
        var sessionSql = options.RenderSessionVariables();
        if (sessionSql is null)
        {
            var cmd = CreateCommand(options);
            try
            {
                cmd.CommandText = sql.CommandText;
                AddParameters(cmd.Parameters, sql.Parameters);
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await DisposeAsync(cmd).ConfigureAwait(false);
            }
        }

        var batch = CreateBatch(options);
        try
        {
            AddBatchCommand(batch, sessionSql);
            var statement = AddBatchCommand(batch, sql);
            await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return statement.RecordsAffected;
        }
        finally
        {
            await DisposeAsync(batch).ConfigureAwait(false);
        }
    }

    public static async ValueTask<int> ExecuteBatchAsync(
        DbOptions options,
        DbBatch batch,
        IEnumerable<RenderedSql> statements,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var sessionSql = options.RenderSessionVariables();
            if (sessionSql is not null)
            {
                AddBatchCommand(batch, sessionSql);
            }

            var count = 0;
            foreach (var statement in statements)
            {
                AddBatchCommand(batch, statement);
                count++;
            }

            if (count == 0)
            {
                return 0;
            }

            return await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await DisposeAsync(batch).ConfigureAwait(false);
        }
    }

    private static DbCommand CreateCommand(DbOptions options)
    {
        var command = options.DbConnector.CreateCommand();
        if (options.CommandTimeoutSeconds is { } seconds)
        {
            command.CommandTimeout = seconds;
        }

        return command;
    }

    internal static DbBatch CreateBatch(DbOptions options)
    {
        var batch = options.DbConnector.CreateBatch();
        if (options.CommandTimeoutSeconds is { } seconds)
        {
            batch.Timeout = seconds;
        }

        return batch;
    }

    private static DbBatchCommand AddBatchCommand(DbBatch batch, RenderedSql sql)
    {
        var batchCommand = batch.CreateBatchCommand();
        batchCommand.CommandText = sql.CommandText;
        AddParameters(batchCommand.Parameters, sql.Parameters);
        batch.BatchCommands.Add(batchCommand);
        return batchCommand;
    }

    private static void AddParameters(DbParameterCollection collection, DbParameter[] parameters)
    {
        foreach (var parameter in parameters)
        {
            try
            {
                collection.Add(parameter);
            }
            catch (InvalidOperationException) when (parameter is ICloneable)
            {
                // The same statement object occurs more than once in a batch: a parameter can only
                // belong to one collection at a time, so later occurrences get a copy.
                collection.Add((DbParameter)((ICloneable)parameter).Clone());
            }
        }
    }

    // Parameters are detached on dispose so that the same query object can be executed again.
    internal static ValueTask DisposeAsync(DbCommand cmd)
    {
        cmd.Parameters.Clear();
        return cmd.DisposeAsync();
    }

    internal static ValueTask DisposeAsync(DbBatch batch)
    {
        foreach (var batchCommand in batch.BatchCommands)
        {
            batchCommand.Parameters.Clear();
        }

        return batch.DisposeAsync();
    }
}

internal sealed class ReaderLease(DbDataReader reader, DbCommand? command, DbBatch? batch)
    : IAsyncDisposable
{
    public DbDataReader Reader => reader;

    public async ValueTask DisposeAsync()
    {
        try
        {
            await reader.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (command is not null)
            {
                await DbExecutor.DisposeAsync(command).ConfigureAwait(false);
            }

            if (batch is not null)
            {
                await DbExecutor.DisposeAsync(batch).ConfigureAwait(false);
            }
        }
    }
}
