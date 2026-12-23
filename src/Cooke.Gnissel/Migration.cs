namespace Cooke.Gnissel;

/// <summary>
/// A change of the database that <c>db.Migrate(...)</c> applies once. See also <see cref="SqlMigration"/> and
/// <see cref="FuncMigration"/>.
/// </summary>
public abstract class Migration
{
    public abstract string Id { get; }

    public abstract ValueTask Migrate(DbContext db, CancellationToken cancellationToken);
}

/// <summary>A migration that executes one SQL text, which may hold several statements separated by <c>;</c>.</summary>
/// <example>
/// <code>new SqlMigration("create users", $"CREATE TABLE users (id integer PRIMARY KEY, name text)")</code>
/// </example>
/// <remarks>
/// PostgreSQL does not accept parameters in DDL, or in a text with several statements: write the values as SQL
/// literals.
/// </remarks>
public sealed class SqlMigration(string id, Sql sql) : Migration
{
    public override string Id => id;

    public override async ValueTask Migrate(DbContext db, CancellationToken cancellationToken) =>
        await db.NonQuery(sql).ExecuteAsync(cancellationToken).ConfigureAwait(false);
}

/// <summary>A migration that runs code.</summary>
public sealed class FuncMigration(string id, Func<DbContext, CancellationToken, ValueTask> migrate)
    : Migration
{
    public override string Id => id;

    public override ValueTask Migrate(DbContext db, CancellationToken cancellationToken) =>
        migrate(db, cancellationToken);
}
