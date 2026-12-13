#region

using Cooke.Gnissel.Npgsql;
using Npgsql;

#endregion

namespace Cooke.Gnissel.Test;

/// <summary>Bulk import with <c>db.Copy(...)</c> (binary COPY FROM STDIN).</summary>
public partial class CopyTests : IClassFixture<ClassLifetime<CopyTests>>, IOneTimeSetup, IAsyncLifetime
{
    private static NpgsqlDataSource _dataSource = null!;
    private static DbContext _db = null!;

    static async Task IOneTimeSetup.OneTimeSetUp()
    {
        _dataSource = Fixture.DataSourceBuilder.Build();
        _db = new DbContext(
            new(new NpgsqlDbAdapter(_dataSource), new DbMappers(new SnakeCaseDbNameProvider()))
        );

        await _dataSource
            .CreateCommand(
                """
                create table copy_users
                (
                    id         integer primary key,
                    name       text not null,
                    email      text,
                    age        integer,
                    status     text not null,
                    created_at timestamptz not null
                );
                create table copy_ids (id integer primary key);
                create table copy_tenant_docs
                (
                    id        integer primary key,
                    title     text not null,
                    tenant_id text not null default current_setting('app.tenant_id')
                );
                """
            )
            .ExecuteNonQueryAsync();
    }

    static async Task IOneTimeSetup.OneTimeTearDown()
    {
        await _dataSource
            .CreateCommand("drop table copy_users; drop table copy_ids; drop table copy_tenant_docs;")
            .ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _dataSource
            .CreateCommand("truncate copy_users, copy_ids, copy_tenant_docs")
            .ExecuteNonQueryAsync();
    }

    private static readonly DateTimeOffset Created = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private static User[] CreateUsers(int count) =>
        Enumerable
            .Range(1, count)
            .Select(i => new User(
                i,
                "User " + i,
                i % 3 == 0 ? null : $"user{i}@example.com",
                i % 2 == 0 ? null : 20 + i % 50,
                i % 2 == 0 ? Status.Active : Status.Inactive,
                Created
            ))
            .ToArray();

    private static Sql CopyUsersSql =>
        $"COPY copy_users (id, name, email, age, status, created_at) FROM STDIN (FORMAT BINARY)";

    private static async Task<User[]> ReadUsers() =>
        await _db.Query<User>($"SELECT * FROM copy_users ORDER BY id").ToArrayAsync();

    [Fact]
    public async Task ImportsRows()
    {
        var users = CreateUsers(5);

        var count = await _db.Copy(CopyUsersSql, users);

        Assert.Equal(5ul, count);
        Assert.Equal(users, await ReadUsers());
    }

    [Fact]
    public async Task ImportsManyRows()
    {
        var users = CreateUsers(20_000);

        Assert.Equal(20_000ul, await _db.Copy(CopyUsersSql, users));
        Assert.Equal(users, await ReadUsers());
    }

    [Fact]
    public async Task ImportsAsyncEnumerable()
    {
        async IAsyncEnumerable<User> Rows()
        {
            foreach (var user in CreateUsers(3))
            {
                await Task.Yield();
                yield return user;
            }
        }

        Assert.Equal(3ul, await _db.Copy(CopyUsersSql, Rows()));
        Assert.Equal(CreateUsers(3), await ReadUsers());
    }

    [Fact]
    public async Task ImportsEmptySequence()
    {
        Assert.Equal(0ul, await _db.Copy(CopyUsersSql, Array.Empty<User>()));
    }

    [Fact]
    public async Task ImportsSingleValues()
    {
        Assert.Equal(3ul, await _db.Copy($"COPY copy_ids (id) FROM STDIN (FORMAT BINARY)", [1, 2, 3]));
        Assert.Equal(
            new[] { 1, 2, 3 },
            await _db.Query<int>($"SELECT id FROM copy_ids ORDER BY id").ToArrayAsync()
        );
    }

    [Fact]
    public async Task IdentifiersCanBeInterpolated()
    {
        await _db.Copy(
            $"COPY {Sql.Id("copy_ids")} ({Sql.Id("id")}) FROM STDIN (FORMAT BINARY)",
            [7]
        );
        Assert.Equal(7, await _db.QuerySingle<int>($"SELECT id FROM copy_ids"));
    }

    [Fact]
    public async Task FailedImportInsertsNothing()
    {
        var users = CreateUsers(3).Append(CreateUsers(1)[0]); // duplicate primary key

        await Assert.ThrowsAsync<PostgresException>(async () => await _db.Copy(CopyUsersSql, users));
        Assert.Empty(await ReadUsers());
    }

    [Fact]
    public async Task ExceptionFromRowsCancelsImport()
    {
        IEnumerable<User> Rows()
        {
            yield return CreateUsers(1)[0];
            throw new InvalidOperationException("boom");
        }

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Copy(CopyUsersSql, Rows())
        );
        Assert.Empty(await ReadUsers());

        // The pooled connection is still usable
        Assert.Equal(1ul, await _db.Copy(CopyUsersSql, CreateUsers(1)));
    }

    [Fact]
    public async Task ImportsInTransaction()
    {
        await _db.Transaction(async tx =>
        {
            await tx.Copy(CopyUsersSql, CreateUsers(2));
            Assert.Equal(2, await tx.QuerySingle<int>($"SELECT count(*)::int FROM copy_users"));
        });

        Assert.Equal(2, (await ReadUsers()).Length);
    }

    [Fact]
    public async Task RolledBackTransactionDiscardsImport()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Transaction(async tx =>
            {
                await tx.Copy(CopyUsersSql, CreateUsers(2));
                throw new InvalidOperationException("rollback");
            })
        );

        Assert.Empty(await ReadUsers());
    }

    [Fact]
    public async Task ImportsInTransactionThroughWrappingConnector()
    {
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _db.Transaction(async tx =>
            {
                // A connector that wraps the transaction's connector, as one that sets a command timeout does
                var wrapped = new DbContext(
                    tx.Options.WithConnector(new TimeoutConnector(tx.Options.DbConnector, 120))
                );
                await wrapped.Copy(CopyUsersSql, CreateUsers(2));
                Assert.Equal(2, await tx.QuerySingle<int>($"SELECT count(*)::int FROM copy_users"));
                throw new InvalidOperationException("rollback");
            })
        );
        Assert.Equal("rollback", exception.Message);

        // The import was part of the rolled back transaction
        Assert.Empty(await ReadUsers());
    }

    [Fact]
    public async Task ImportsThroughWrappingConnector()
    {
        var wrapped = new DbContext(_db.Options.WithConnector(new TimeoutConnector(_db.Options.DbConnector, 120)));

        Assert.Equal(3ul, await wrapped.Copy(CopyUsersSql, CreateUsers(3)));
    }

    private sealed class TimeoutConnector(Services.IDbConnector inner, int seconds) : Services.IDbConnector
    {
        public bool IsInTransaction => inner.IsInTransaction;

        public System.Data.Common.DbConnection CreateConnection() => inner.CreateConnection();

        public System.Data.Common.DbCommand CreateCommand()
        {
            var command = inner.CreateCommand();
            command.CommandTimeout = seconds;
            return command;
        }

        public System.Data.Common.DbBatch CreateBatch()
        {
            var batch = inner.CreateBatch();
            batch.Timeout = seconds;
            return batch;
        }
    }

    [Fact]
    public async Task SessionVariablesApplyToImport()
    {
        var tenantDb = _db.WithSessionVariables(("app.tenant_id", "tenant-a"));

        await tenantDb.Copy(
            $"COPY copy_tenant_docs (id, title) FROM STDIN (FORMAT BINARY)",
            [new Doc(1, "a"), new Doc(2, "b")]
        );

        Assert.Equal(
            new[] { "tenant-a", "tenant-a" },
            await _db.Query<string>($"SELECT tenant_id FROM copy_tenant_docs ORDER BY id").ToArrayAsync()
        );
    }

    [Fact]
    public async Task SessionVariablesApplyToImportInTransaction()
    {
        var tenantDb = _db.WithSessionVariables(("app.tenant_id", "tenant-b"));

        await tenantDb.Transaction(async tx =>
        {
            await tx.Copy(
                $"COPY copy_tenant_docs (id, title) FROM STDIN (FORMAT BINARY)",
                [new Doc(1, "a")]
            );
        });

        Assert.Equal("tenant-b", await _db.QuerySingle<string>($"SELECT tenant_id FROM copy_tenant_docs"));
    }

    [Fact]
    public async Task ThrowingSessionVariablesProviderPreventsImport()
    {
        var db = _db.WithSessionVariables(() => throw new InvalidOperationException("No tenant"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.Copy($"COPY copy_tenant_docs (id, title) FROM STDIN (FORMAT BINARY)", [new Doc(1, "a")])
        );
        Assert.Equal(0, await _db.QuerySingle<int>($"SELECT count(*)::int FROM copy_tenant_docs"));
    }

    [Fact]
    public async Task ColumnsInAnotherOrderThanTheTypeAreRejected()
    {
        var exception = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await _db.Copy(
                $"COPY copy_users (id, email, name, age, status, created_at) FROM STDIN (FORMAT BINARY)",
                CreateUsers(1)
            )
        );
        Assert.Contains("id, name, email, age, status, created_at", exception.Message);
    }

    [Fact]
    public async Task WrongNumberOfColumnsIsRejected()
    {
        var exception = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await _db.Copy($"COPY copy_users (id, name) FROM STDIN (FORMAT BINARY)", CreateUsers(1))
        );
        Assert.Contains("2 column(s)", exception.Message);
    }

    [Fact]
    public async Task ParametersAreRejected()
    {
        var table = "copy_ids";
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await _db.Copy($"COPY {table} (id) FROM STDIN (FORMAT BINARY)", [1])
        );
    }

    private enum Status
    {
        Active,
        Inactive,
    }

    private record User(
        int Id,
        string Name,
        string? Email,
        int? Age,
        Status Status,
        DateTimeOffset CreatedAt
    );

    private record Doc(int Id, string Title);

    [DbMappers(EnumMappingTechnique = MappingTechnique.AsString)]
    private partial class DbMappers;
}
