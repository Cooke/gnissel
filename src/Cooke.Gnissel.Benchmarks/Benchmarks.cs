using BenchmarkDotNet.Attributes;
using Cooke.Gnissel.Npgsql;
using Dapper;
using Npgsql;

namespace Cooke.Gnissel.Benchmarks;

/// <summary>Shared setup: one data source for all three libraries, so that only the mapping layer differs.</summary>
[MemoryDiagnoser]
public abstract class BenchmarkBase
{
    protected NpgsqlDataSource DataSource = null!;
    protected DbContext Db = null!;

    // Same database, with Npgsql's automatic statement preparation turned on
    protected NpgsqlDataSource PreparingDataSource = null!;
    protected DbContext PreparingDb = null!;

    [GlobalSetup]
    public virtual void Setup()
    {
        DataSource = Database.CreateDataSource();
        Db = new DbContext(new NpgsqlDbAdapter(DataSource), new Mappers(new SnakeCaseDbNameProvider()));
        PreparingDataSource = Database.CreateDataSource(autoPrepare: true);
        PreparingDb = new DbContext(
            new NpgsqlDbAdapter(PreparingDataSource),
            new Mappers(new SnakeCaseDbNameProvider())
        );
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        DataSource.Dispose();
        PreparingDataSource.Dispose();
    }

    protected static User ReadUser(NpgsqlDataReader reader) =>
        new(
            reader.GetInt32(0),
            reader.GetString(1),
            reader.GetInt32(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.GetInt32(11),
            reader.GetInt32(12),
            reader.GetInt32(13),
            reader.GetInt32(14),
            reader.IsDBNull(15) ? null : reader.GetInt32(15),
            reader.IsDBNull(16) ? null : reader.GetInt32(16),
            reader.IsDBNull(17) ? null : reader.GetInt32(17),
            reader.IsDBNull(18) ? null : reader.GetInt32(18)
        );
}

/// <summary>Many wide rows: dominated by the cost of mapping a row.</summary>
public class ReadRows : BenchmarkBase
{
    [Params(1000)]
    public int Rows;

    [Benchmark(Baseline = true)]
    public async Task<List<User>> Npgsql()
    {
        await using var command = DataSource.CreateCommand("SELECT * FROM users WHERE id <= $1");
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = Rows });
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<User>();
        while (await reader.ReadAsync())
        {
            result.Add(ReadUser(reader));
        }

        return result;
    }

    [Benchmark]
    public async Task<List<User>> Gnissel() =>
        await Db.Query<User>($"SELECT * FROM users WHERE id <= {Rows}").ToListAsync();

    [Benchmark]
    public async Task<List<User>> Dapper()
    {
        await using var connection = DataSource.CreateConnection();
        return (
            await connection.QueryAsync<User>("SELECT * FROM users WHERE id <= @Rows", new { Rows })
        ).AsList();
    }
}

/// <summary>One row by primary key: dominated by the fixed cost per statement.</summary>
public class ReadSingle : BenchmarkBase
{
    private int _id = 4711;

    [Benchmark(Baseline = true)]
    public async Task<User> Npgsql()
    {
        await using var command = DataSource.CreateCommand("SELECT * FROM users WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = _id });
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return ReadUser(reader);
    }

    [Benchmark]
    public async Task<User> Gnissel() =>
        await Db.QuerySingle<User>($"SELECT * FROM users WHERE id = {_id}");

    [Benchmark]
    public async Task<User> GnisselAutoPrepare() =>
        await PreparingDb.QuerySingle<User>($"SELECT * FROM users WHERE id = {_id}");

    [Benchmark]
    public async Task<User> Dapper()
    {
        await using var connection = DataSource.CreateConnection();
        return await connection.QuerySingleAsync<User>(
            "SELECT * FROM users WHERE id = @id",
            new { id = _id }
        );
    }
}

/// <summary>A scalar: the smallest possible query.</summary>
public class ReadScalar : BenchmarkBase
{
    private int _id = 4711;

    [Benchmark(Baseline = true)]
    public async Task<string> Npgsql()
    {
        await using var command = DataSource.CreateCommand("SELECT name FROM users WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = _id });
        return (string)(await command.ExecuteScalarAsync())!;
    }

    [Benchmark]
    public async Task<string> Gnissel() =>
        await Db.QuerySingle<string>($"SELECT name FROM users WHERE id = {_id}");

    [Benchmark]
    public async Task<string> Dapper()
    {
        await using var connection = DataSource.CreateConnection();
        return (
            await connection.ExecuteScalarAsync<string>(
                "SELECT name FROM users WHERE id = @id",
                new { id = _id }
            )
        )!;
    }
}

/// <summary>A statement with parameters and no result.</summary>
public class Update : BenchmarkBase
{
    private int _value = 42;
    private string _note = "benchmark";

    [Benchmark(Baseline = true)]
    public async Task<int> Npgsql()
    {
        await using var command = DataSource.CreateCommand(
            "UPDATE counters SET value = $1, note = $2 WHERE id = $3"
        );
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = _value });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = _note });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 1 });
        return await command.ExecuteNonQueryAsync();
    }

    [Benchmark]
    public async Task<int> Gnissel() =>
        await Db.NonQuery($"UPDATE counters SET value = {_value}, note = {_note} WHERE id = {1}");

    [Benchmark]
    public async Task<int> Dapper()
    {
        await using var connection = DataSource.CreateConnection();
        return await connection.ExecuteAsync(
            "UPDATE counters SET value = @value, note = @note WHERE id = 1",
            new { value = _value, note = _note }
        );
    }
}

/// <summary>
/// Inserting many rows: binary COPY compared with the other ways of inserting. The table is emptied before
/// every iteration, so each iteration measures one insert of <see cref="Rows"/> rows.
/// </summary>
[WarmupCount(2)]
[IterationCount(20)]
public class InsertRows : BenchmarkBase
{
    [Params(100, 1_000, 10_000)]
    public int Rows;

    private NewUser[] _users = [];

    public override void Setup()
    {
        base.Setup();
        _users = Enumerable
            .Range(1, Rows)
            .Select(i => new NewUser(i, "User " + i, 20 + i % 50, i % 3 == 0 ? null : $"user{i}@example.com"))
            .ToArray();
    }

    [IterationSetup]
    public void Truncate()
    {
        using var command = DataSource.CreateCommand("TRUNCATE inserted_users");
        command.ExecuteNonQuery();
    }

    /// <summary>Hand written binary COPY with Npgsql.</summary>
    [Benchmark(Baseline = true)]
    public async Task<ulong> Npgsql()
    {
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var importer = await connection.BeginBinaryImportAsync(
            "COPY inserted_users (id, name, age, email) FROM STDIN (FORMAT BINARY)"
        );
        foreach (var user in _users)
        {
            await importer.StartRowAsync();
            await importer.WriteAsync(user.Id);
            await importer.WriteAsync(user.Name);
            await importer.WriteAsync(user.Age);
            await importer.WriteAsync(user.Email);
        }

        return await importer.CompleteAsync();
    }

    [Benchmark]
    public async Task<ulong> GnisselCopy() =>
        await Db.Copy($"COPY inserted_users (id, name, age, email) FROM STDIN (FORMAT BINARY)", _users);

    /// <summary>One INSERT with one array parameter per column, written by hand.</summary>
    [Benchmark]
    public async Task<int> GnisselUnnest()
    {
        var ids = new int[_users.Length];
        var names = new string[_users.Length];
        var ages = new int[_users.Length];
        var emails = new string?[_users.Length];
        for (var i = 0; i < _users.Length; i++)
        {
            (ids[i], names[i], ages[i], emails[i]) = _users[i];
        }

        return await Db.NonQuery(
            $"INSERT INTO inserted_users (id, name, age, email) SELECT * FROM unnest({ids}, {names}, {ages}, {emails})"
        );
    }

    /// <summary>The same statement with <c>Sql.Unnest</c>: the arrays come from the generated writer.</summary>
    [Benchmark]
    public async Task<int> GnisselSqlUnnest() =>
        await Db.NonQuery($"INSERT INTO inserted_users (id, name, age, email) SELECT * FROM {Sql.Unnest(_users)}");

    /// <summary>One INSERT per row, all sent in one round trip.</summary>
    [Benchmark]
    public async Task<int> GnisselBatch() =>
        await Db.Batch(
            _users.Select(u =>
                Db.NonQuery(
                    $"INSERT INTO inserted_users (id, name, age, email) VALUES ({u.Id}, {u.Name}, {u.Age}, {u.Email})"
                )
            )
        );

    /// <summary>One INSERT and one round trip per row, in a transaction.</summary>
    [Benchmark]
    public async Task GnisselPerRow() =>
        await Db.Transaction(async tx =>
        {
            foreach (var u in _users)
            {
                await tx.NonQuery(
                    $"INSERT INTO inserted_users (id, name, age, email) VALUES ({u.Id}, {u.Name}, {u.Age}, {u.Email})"
                );
            }
        });

    /// <summary>Dapper executes the INSERT once per row (one round trip each), in a transaction.</summary>
    [Benchmark]
    public async Task<int> Dapper()
    {
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var count = await connection.ExecuteAsync(
            "INSERT INTO inserted_users (id, name, age, email) VALUES (@Id, @Name, @Age, @Email)",
            _users,
            transaction
        );
        await transaction.CommitAsync();
        return count;
    }
}
