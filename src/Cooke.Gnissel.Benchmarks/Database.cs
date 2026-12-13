using Npgsql;

namespace Cooke.Gnissel.Benchmarks;

public static class Database
{
    public const string ConnectionStringVariable = "GNISSEL_BENCHMARK_CONNECTION_STRING";

    public const int UserCount = 10_000;

    public static NpgsqlDataSource CreateDataSource(bool autoPrepare = false)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable(ConnectionStringVariable)
                ?? throw new InvalidOperationException(
                    $"{ConnectionStringVariable} is not set. Start the benchmarks through Program.cs."
                )
        );
        if (autoPrepare)
        {
            connectionString.MaxAutoPrepare = 20;
            connectionString.AutoPrepareMinUsages = 2;
        }

        return NpgsqlDataSource.Create(connectionString.ConnectionString);
    }

    public static async Task Seed(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand(
            $"""
            create table users
            (
                id   integer primary key,
                name text not null,
                age  integer not null,
                str1 text not null,
                str2 text not null,
                str3 text not null,
                str4 text not null,
                str5 text,
                str6 text,
                str7 text,
                str8 text,
                int1 integer not null,
                int2 integer not null,
                int3 integer not null,
                int4 integer not null,
                int5 integer,
                int6 integer,
                int7 integer,
                int8 integer
            );

            insert into users
            select i, 'Bob' || i, 20 + i % 50,
                   md5(i::text), md5((i + 1)::text), md5((i + 2)::text), md5((i + 3)::text),
                   md5((i + 4)::text), md5((i + 5)::text), md5((i + 6)::text), null,
                   i, i * 2, i * 3, i * 4, i * 5, i * 6, i * 7, null
            from generate_series(1, {UserCount}) as i;

            create table counters (id integer primary key, value integer not null, note text not null);

            create table inserted_users (id integer primary key, name text not null, age integer not null, email text);
            insert into counters values (1, 0, '');

            analyze;
            """
        );
        await command.ExecuteNonQueryAsync();
    }
}

public record User(
    int Id,
    string Name,
    int Age,
    string Str1,
    string Str2,
    string Str3,
    string Str4,
    string? Str5,
    string? Str6,
    string? Str7,
    string? Str8,
    int Int1,
    int Int2,
    int Int3,
    int Int4,
    int? Int5,
    int? Int6,
    int? Int7,
    int? Int8
);

public record NewUser(int Id, string Name, int Age, string? Email);

[DbMappers]
public partial class Mappers;
