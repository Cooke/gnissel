using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using Cooke.Gnissel.Benchmarks;
using Npgsql;
using Testcontainers.PostgreSql;

// Usage (Docker must be running):
//   dotnet run -c Release --project Cooke.Gnissel.Benchmarks -- --filter *
//   dotnet run -c Release --project Cooke.Gnissel.Benchmarks -- --filter *ReadRows*
//

await using var postgres = new PostgreSqlBuilder("postgres:18-alpine").Build();
await postgres.StartAsync();
var connectionString = postgres.GetConnectionString();
Environment.SetEnvironmentVariable(Database.ConnectionStringVariable, connectionString);

await using (var dataSource = NpgsqlDataSource.Create(connectionString))
{
    await Database.Seed(dataSource);
}

// In process: the out-of-process toolchain of this BenchmarkDotNet version does not know .NET 11
var config = DefaultConfig.Instance.AddJob(Job.Default.WithToolchain(InProcessEmitToolchain.Instance));
BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
