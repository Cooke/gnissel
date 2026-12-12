# Dependency injection

`AddGnissel` is in the `Cooke.Gnissel.Npgsql` package (namespace `Microsoft.Extensions.DependencyInjection`).

```csharp
builder.Services.AddGnissel<DbContext>(connectionString, new Mappers(new SnakeCaseDbNameProvider()));
```

This registers the context as a singleton, which is the right lifetime: a context is thread safe and holds no
connection. The data source is created from the connection string and disposed with the service provider. To
configure the data source yourself, pass a factory instead:

```csharp
builder.Services.AddGnissel<DbContext>(
    sp => new NpgsqlDataSourceBuilder(connectionString).UseLoggerFactory(sp.GetService<ILoggerFactory>()).Build(),
    new Mappers(new SnakeCaseDbNameProvider()));
```

## Your own context type

A derived context is a good place for the application's queries. It must implement `IDbContext<TSelf>` so that
the library can create copies of it for transactions and session variables:

```csharp
public class AppDbContext(DbOptions options) : DbContext(options), IDbContext<AppDbContext>
{
    public static AppDbContext Create(DbOptions options) => new(options);

    public SingleOrDefaultQuery<User> UserByName(string name) =>
        QuerySingleOrDefault<User>($"SELECT * FROM users WHERE name = {name}");
}

builder.Services.AddGnissel<AppDbContext>(connectionString, new Mappers(new SnakeCaseDbNameProvider()));
```

## Scoped contexts with session variables

With a third argument the context is registered as scoped and every statement runs with the given session
variables. This is used for [row level security](postgresql-row-level-security.md):

```csharp
builder.Services.AddGnissel<AppDbContext>(
    connectionString,
    new Mappers(new SnakeCaseDbNameProvider()),
    sp => [Session.TenantId.Set(sp.GetRequiredService<ITenantAccessor>().TenantId)]);
```

`RootDbContext<AppDbContext>` is also registered (singleton); its `Context` has no session variables.
