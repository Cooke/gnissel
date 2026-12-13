using System.Collections.Immutable;
using System.Data.Common;
using System.Text.RegularExpressions;
using Npgsql;

namespace Cooke.Gnissel.Npgsql;

/// <summary>Bulk import with PostgreSQL's binary <c>COPY ... FROM STDIN</c>.</summary>
public static partial class NpgsqlCopyExtensions
{
    /// <summary>
    /// Imports <paramref name="rows"/> with a binary <c>COPY ... FROM STDIN (FORMAT BINARY)</c> statement, the fastest
    /// way to insert large numbers of rows into PostgreSQL. Each row is written by the generated writer of
    /// <typeparamref name="T"/>: one value per column, in the order of the type's members, so list the columns in
    /// that order. The import is atomic: when it fails or is cancelled no rows are inserted.
    /// </summary>
    /// <remarks>
    /// COPY cannot be sent in a batch. Session variables are therefore applied in a transaction of their own
    /// around the import (or in the surrounding transaction, inside <c>Transaction(...)</c>). The statement cannot
    /// have parameters; interpolate <see cref="Sql.Id"/> for dynamic table or column names.
    /// </remarks>
    /// <returns>The number of imported rows.</returns>
    /// <example>
    /// <code>
    /// await db.Copy($"COPY users (id, name, email) FROM STDIN (FORMAT BINARY)", users);
    /// </code>
    /// </example>
    public static ValueTask<ulong> Copy<T>(
        this DbContext db,
        Sql sql,
        IEnumerable<T> rows,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(rows);
        return Execute<T>(
            db.Options,
            sql,
            async (importer, writer, buffer, ct) =>
            {
                foreach (var row in rows)
                {
                    writer(row, buffer);
                    await buffer.WriteRowAsync(importer, ct).ConfigureAwait(false);
                }
            },
            cancellationToken
        );
    }

    /// <inheritdoc cref="Copy{T}(DbContext,Sql,IEnumerable{T},CancellationToken)"/>
    public static ValueTask<ulong> Copy<T>(
        this DbContext db,
        Sql sql,
        IAsyncEnumerable<T> rows,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(rows);
        return Execute<T>(
            db.Options,
            sql,
            async (importer, writer, buffer, ct) =>
            {
                await foreach (var row in rows.WithCancellation(ct).ConfigureAwait(false))
                {
                    writer(row, buffer);
                    await buffer.WriteRowAsync(importer, ct).ConfigureAwait(false);
                }
            },
            cancellationToken
        );
    }

    private static async ValueTask<ulong> Execute<T>(
        DbOptions options,
        Sql sql,
        Func<NpgsqlBinaryImporter, ObjectWriterFunc<T>, RowBuffer, CancellationToken, Task> writeRows,
        CancellationToken cancellationToken
    )
    {
        var rendered = options.RenderSql(sql);
        if (rendered.Parameters.Length > 0)
        {
            throw new ArgumentException(
                "A COPY statement cannot have parameters. Interpolate Sql.Id(...) for dynamic table or column names.",
                nameof(sql)
            );
        }

        var writer = options.GetWriter<T>();
        ValidateColumns(rendered.CommandText, typeof(T), writer.WriteDescriptors);

        // Rendered first: a provider that throws (no tenant) must prevent the import before any work is done
        var sessionSql = options.RenderSessionVariables();

        // A command of the connector tells where statements run: inside Transaction(...) it is bound to the
        // transaction's connection, otherwise it has none. Asking the connector (and not checking its type) also
        // works through connectors that wrap another, and carries their command timeout.
        NpgsqlConnection connection;
        DbTransaction? transaction;
        int timeout;
        var ownsConnection = false;
        var probe = options.DbConnector.CreateCommand();
        await using (probe.ConfigureAwait(false))
        {
            timeout = options.CommandTimeoutSeconds ?? probe.CommandTimeout;
            if (BoundConnection(probe) is { } bound)
            {
                connection = AsNpgsql(bound);
                transaction = probe.Transaction;
            }
            else
            {
                connection = AsNpgsql(options.DbConnector.CreateConnection());
                transaction = null;
                ownsConnection = true;
            }
        }

        DbTransaction? ownTransaction = null;
        try
        {
            if (ownsConnection)
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            if (sessionSql is not null)
            {
                // set_config(..., true) lasts until the end of the transaction, so the import needs one
                if (transaction is null)
                {
                    ownTransaction = await connection
                        .BeginTransactionAsync(cancellationToken)
                        .ConfigureAwait(false);
                    transaction = ownTransaction;
                }

                await using var command = new NpgsqlCommand(
                    sessionSql.CommandText,
                    connection,
                    (NpgsqlTransaction)transaction
                )
                {
                    CommandTimeout = timeout,
                };
                command.Parameters.AddRange(sessionSql.Parameters);
                try
                {
                    await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    command.Parameters.Clear();
                }
            }

            ulong count;
            var importer = await connection
                .BeginBinaryImportAsync(rendered.CommandText, cancellationToken)
                .ConfigureAwait(false);
            await using (importer.ConfigureAwait(false))
            {
                importer.Timeout = TimeSpan.FromSeconds(timeout);
                // Disposing the importer without completing it cancels the import
                await writeRows(importer, writer.Write, new RowBuffer(), cancellationToken)
                    .ConfigureAwait(false);
                count = await importer.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }

            if (ownTransaction is not null)
            {
                await ownTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            return count;
        }
        finally
        {
            if (ownTransaction is not null)
            {
                await ownTransaction.DisposeAsync().ConfigureAwait(false);
            }

            if (ownsConnection)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static DbConnection? BoundConnection(DbCommand command)
    {
        try
        {
            return command.Connection;
        }
        catch (NotSupportedException)
        {
            // A command of a data source (a pooled connector) has no connection of its own
            return null;
        }
    }

    private static NpgsqlConnection AsNpgsql(DbConnection connection) =>
        connection as NpgsqlConnection
        ?? throw new NotSupportedException(
            $"Copy requires an Npgsql connection, but the context uses {connection.GetType()}."
        );

    // Catches the mistake that cannot be detected by the database when two columns have the same type: the
    // columns listed in another order than the values are written.
    private static void ValidateColumns(
        string commandText,
        Type rowType,
        ImmutableArray<WriteDescriptor> descriptors
    )
    {
        var match = ColumnListRegex().Match(commandText);
        if (!match.Success)
        {
            return;
        }

        var expected = new string[descriptors.Length];
        for (var i = 0; i < descriptors.Length; i++)
        {
            if (descriptors[i] is not ColumnWriteDescriptor { Name: var name })
            {
                // A single value (for example COPY ... (id) with rows of int): no names to compare with
                return;
            }

            expected[i] = name;
        }

        var listed = match
            .Groups["columns"]
            .Value.Split(',')
            .Select(x => x.Trim())
            .Select(x =>
                x is ['"', .., '"'] ? x[1..^1].Replace("\"\"", "\"") : x.ToLowerInvariant()
            )
            .ToArray();

        var expectedList = string.Join(", ", expected);
        if (listed.Length != expected.Length)
        {
            throw new ArgumentException(
                $"The COPY statement lists {listed.Length} column(s), but {rowType} is written as {expected.Length} value(s) per row: {expectedList}."
            );
        }

        if (
            !listed.SequenceEqual(expected, StringComparer.OrdinalIgnoreCase)
            && listed.Order(StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(
                    expected.Order(StringComparer.OrdinalIgnoreCase),
                    StringComparer.OrdinalIgnoreCase
                )
        )
        {
            throw new ArgumentException(
                $"The columns of the COPY statement must be listed in the order the values of {rowType} are written: {expectedList}."
            );
        }
    }

    [GeneratedRegex(
        @"^\s*COPY\s+[^(]+?\s*\((?<columns>[^)]*)\)\s*FROM\s+STDIN\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex ColumnListRegex();

    /// <summary>
    /// Collects the values of one row from the generated writer, so that they can be written asynchronously.
    /// The slots are reused for every row, so writing a row does not allocate.
    /// </summary>
    private sealed class RowBuffer : IParameterWriter
    {
        private Slot[] _slots = new Slot[16];
        private int _count;

        public void Write<TValue>(TValue value, string? dbType = null)
        {
            if (_count == _slots.Length)
            {
                Array.Resize(ref _slots, _count * 2);
            }

            if (_slots[_count] is Slot<TValue> slot && slot.DbType == dbType)
            {
                slot.Value = value;
            }
            else
            {
                _slots[_count] = new Slot<TValue>(value, dbType);
            }

            _count++;
        }

        public async Task WriteRowAsync(NpgsqlBinaryImporter importer, CancellationToken ct)
        {
            var count = _count;
            _count = 0;
            await importer.StartRowAsync(ct).ConfigureAwait(false);
            for (var i = 0; i < count; i++)
            {
                await _slots[i].WriteAsync(importer, ct).ConfigureAwait(false);
            }
        }
    }

    private abstract class Slot
    {
        public abstract Task WriteAsync(NpgsqlBinaryImporter importer, CancellationToken ct);
    }

    private sealed class Slot<TValue>(TValue value, string? dbType) : Slot
    {
        public TValue Value = value;

        public string? DbType { get; } = dbType;

        public override Task WriteAsync(NpgsqlBinaryImporter importer, CancellationToken ct)
        {
            var value = Value;
            Value = default!; // Do not keep the previous row alive
            return DbType is null
                ? importer.WriteAsync(value, ct)
                : importer.WriteAsync(value, DbType, ct);
        }
    }
}
