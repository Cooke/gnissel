using System.Globalization;
using System.Text.RegularExpressions;

namespace Cooke.Gnissel.Npgsql;

/// <summary>
/// Defines a PostgreSQL session variable (a custom setting such as <c>app.tenant_id</c>) once, so that the
/// application (which sets it) and the DDL (row level security policies and column defaults, which read
/// it) cannot drift apart.
/// </summary>
/// <example>
/// <code>
/// public static readonly SessionVariable&lt;Guid&gt; TenantId = new("app.tenant_id", "uuid");
///
/// // In a migration: plain SQL, the variable is read with {TenantId.Current}
/// await db.NonQuery($"ALTER TABLE users ENABLE ROW LEVEL SECURITY");
/// await db.NonQuery($"ALTER TABLE users FORCE ROW LEVEL SECURITY");
/// await db.NonQuery($"CREATE POLICY tenant_isolation ON users USING (tenant_id = {TenantId.Current}) WITH CHECK (tenant_id = {TenantId.Current})");
/// await db.NonQuery($"ALTER TABLE users ALTER COLUMN tenant_id SET DEFAULT {TenantId.Current}");
///
/// // At runtime: every statement of tenantDb runs with the variable set
/// var tenantDb = db.WithSessionVariables(TenantId.Set(tenantId));
/// </code>
/// </example>
/// <typeparam name="T">The .NET type of the value, for example <see cref="Guid"/>, <see cref="int"/> or <see cref="string"/>.</typeparam>
public sealed partial class SessionVariable<T>
    where T : notnull
{
    /// <param name="name">The setting name. PostgreSQL requires a dotted name, for example <c>app.tenant_id</c>.</param>
    /// <param name="dbType">The PostgreSQL type the value is cast to when read, for example <c>uuid</c>, <c>integer</c>, <c>bigint</c> or <c>text</c>.</param>
    public SessionVariable(string name, string dbType)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(dbType);

        // Both end up as SQL text in Current, so only plain names are accepted
        if (!NameRegex().IsMatch(name))
        {
            throw new ArgumentException(
                "A session variable must be a dotted lower case name such as app.tenant_id.",
                nameof(name)
            );
        }

        if (!TypeNameRegex().IsMatch(dbType))
        {
            throw new ArgumentException(
                "The database type must be a plain PostgreSQL type name such as uuid, integer or text.",
                nameof(dbType)
            );
        }

        Name = name;
        DbType = dbType;
        Current = $"{Sql.Inject($"NULLIF(current_setting('{name}', true), '')::{dbType}")}";
    }

    public string Name { get; }

    public string DbType { get; }

    /// <summary>
    /// SQL expression reading the variable: <c>NULLIF(current_setting('app.tenant_id', true), '')::uuid</c>.
    /// It is NULL when the variable is not set, so a policy comparing a column with it matches no rows and
    /// rejects all writes (fail closed). The NULLIF is needed because a pooled connection on which the
    /// variable has been set before reports an empty string instead of NULL.
    /// </summary>
    public Sql Current { get; }

    /// <summary>Creates the value to pass to <c>WithSessionVariables</c> / <c>AddGnissel</c>.</summary>
    public SessionVariable Set(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var text = value is IFormattable formattable
            ? formattable.ToString(null, CultureInfo.InvariantCulture)
            : value.ToString();
        return new SessionVariable(
            Name,
            text ?? throw new ArgumentException("The value has no text representation.", nameof(value))
        );
    }

    public override string ToString() => Name;

    [GeneratedRegex(@"^[a-z_][a-z0-9_]*(\.[a-z_][a-z0-9_]*)+$")]
    private static partial Regex NameRegex();

    [GeneratedRegex(@"^[a-zA-Z_][a-zA-Z0-9_]*( [a-zA-Z_][a-zA-Z0-9_]*)*$")]
    private static partial Regex TypeNameRegex();
}
