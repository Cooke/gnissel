using System.Diagnostics;
using Cooke.Gnissel.Queries;
using Cooke.Gnissel.Services;
using Cooke.Gnissel.Services.Implementations;
using Microsoft.Extensions.Logging;

namespace Cooke.Gnissel.Npgsql;

public partial class NpgsqlDbAdapter
{
    // Arbitrary constant ("gnissel" in hex-speak) identifying the migration advisory lock
    private const long MigrationLockId = 0x676E697373656C;

    public async ValueTask Migrate(
        IReadOnlyCollection<Migration> migrations,
        CancellationToken cancellationToken
    )
    {
        var connection = dataSource.CreateConnection();
        await using var _ = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        var mapperProvider = new MapperProvider();
        var db = new DbContext(
            new DbOptions(this, mapperProvider, new FixedConnectionDbConnector(connection, this))
        );

        // A session level advisory lock serializes concurrent migrators (for example several app instances starting)
        await db.NonQuery($"SELECT pg_advisory_lock({MigrationLockId})")
            .ExecuteAsync(cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await db.NonQuery(
                    $"""
                    CREATE TABLE IF NOT EXISTS __migration_history
                    (
                        id text primary key,
                        applied_at timestamp with time zone
                    )
                    """
                )
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);

            var appliedMigrationIds = await db.Query<string>($"SELECT id FROM __migration_history")
                .ToHashSetAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var migration in migrations)
            {
                if (!appliedMigrationIds.Add(migration.Id))
                {
                    continue;
                }

                var transaction = await connection
                    .BeginTransactionAsync(cancellationToken)
                    .ConfigureAwait(false);
                await using var __ = transaction.ConfigureAwait(false);
                var transactionDb = new DbContext(
                    new DbOptions(
                        this,
                        mapperProvider,
                        new FixedConnectionDbConnector(connection, this, transaction)
                    )
                );

                var sw = Stopwatch.StartNew();
                _logger.LogInformation("Applying migration: {Id}", migration.Id);
                await migration.Migrate(transactionDb, cancellationToken).ConfigureAwait(false);
                await transactionDb
                    .NonQuery(
                        $"INSERT INTO __migration_history (id, applied_at) VALUES ({migration.Id}, now())"
                    )
                    .ExecuteAsync(cancellationToken)
                    .ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                _logger.LogInformation(
                    "Applied migration: {Id} in {Elapsed}",
                    migration.Id,
                    sw.Elapsed
                );
            }
        }
        finally
        {
            if (connection.State == System.Data.ConnectionState.Open)
            {
                try
                {
                    await db.NonQuery($"SELECT pg_advisory_unlock({MigrationLockId})")
                        .ExecuteAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    // The lock is released when the connection is closed; do not hide the original exception
                    _logger.LogWarning(e, "Failed to release the migration lock explicitly");
                }
            }
        }
    }

    private class FieldValueObjectReaderProvider : IObjectReaderProvider
    {
        public ObjectReader<TOut> Get<TOut>() =>
            new(
                (reader, ordinalReader) => reader.GetFieldValue<TOut>(ordinalReader.Read()),
                () => [new NextOrdinalReadDescriptor()]
            );

        public IObjectReader Get(Type type) =>
            throw new NotSupportedException(
                "The DbContext passed to migrations only supports single value queries. Use your application's DbContext inside the migration if you need mapped types."
            );
    }

    private class FieldValueObjectWriterProvider : IObjectWriterProvider
    {
        public ObjectWriter<TOut> Get<TOut>() =>
            new(
                (value, writer) => writer.Write(value),
                () => [new UnspecifiedColumnWriteDescriptor()]
            );

        public IObjectWriter Get(Type type) =>
            throw new NotSupportedException(
                "The DbContext passed to migrations only supports parameters of database native types."
            );
    }

    private class MapperProvider : IMapperProvider
    {
        public IObjectReaderProvider ReaderProvider { get; } = new FieldValueObjectReaderProvider();

        public IObjectWriterProvider WriterProvider { get; } = new FieldValueObjectWriterProvider();

        public IDbNameProvider NameProvider { get; } = new DefaultDbNameProvider();
    }
}
