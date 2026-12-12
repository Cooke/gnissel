using System.Text.RegularExpressions;

namespace Cooke.Gnissel.Npgsql;

/// <summary>
/// Helpers for PostgreSQL row level security (RLS) in multi-tenant applications.
/// </summary>
/// <remarks>
/// <para>How the pieces fit together:</para>
/// <list type="number">
/// <item>Every tenant-owned table has a tenant column and a policy comparing it to a session variable
/// (create it in a migration with <see cref="EnableTenantIsolation"/>).</item>
/// <item>The application executes statements through a context created with
/// <c>db.WithSessionVariables(("app.tenant_id", tenantId))</c>. Gnissel sets the variable transaction-locally
/// in the same round trip as each statement, which is safe with connection pooling.</item>
/// <item>The application connects as a role that is not a superuser and does not have BYPASSRLS. The policy
/// is created with FORCE so it also applies to the table owner.</item>
/// </list>
/// <para>When the variable is not set, the policy matches no rows and rejects all writes (fail closed).</para>
/// </remarks>
public static partial class RowLevelSecurity
{
    /// <summary>The conventional session variable name used for the current tenant.</summary>
    public const string DefaultTenantVariable = "app.tenant_id";

    /// <summary>
    /// Creates the statements that enable tenant isolation on a table: enable and force row level security,
    /// (re)create a policy restricting all reads and writes to rows where <paramref name="tenantColumn"/>
    /// equals the session variable, and optionally default the column to the session variable so that inserts
    /// do not have to specify the tenant. The statements are idempotent. Execute them with
    /// <c>await db.Batch(statements.Select(db.NonQuery))</c> or use <see cref="EnableTenantIsolationAsync"/>.
    /// </summary>
    /// <param name="table">The table name (quoted as an identifier).</param>
    /// <param name="tenantColumn">The tenant id column (quoted as an identifier).</param>
    /// <param name="tenantColumnType">The PostgreSQL type of the tenant column, e.g. uuid, integer, bigint or text.</param>
    /// <param name="sessionVariable">The session variable holding the current tenant id.</param>
    /// <param name="setColumnDefault">Default the tenant column to the current tenant on insert.</param>
    /// <param name="policyName">The policy name.</param>
    public static Sql[] EnableTenantIsolation(
        string table,
        string tenantColumn = "tenant_id",
        string tenantColumnType = "uuid",
        string sessionVariable = DefaultTenantVariable,
        bool setColumnDefault = true,
        string policyName = "tenant_isolation"
    )
    {
        if (!SessionVariableRegex().IsMatch(sessionVariable))
        {
            throw new ArgumentException(
                "Session variable must be a dotted lower case name such as app.tenant_id.",
                nameof(sessionVariable)
            );
        }

        if (!TypeNameRegex().IsMatch(tenantColumnType))
        {
            throw new ArgumentException(
                "Tenant column type must be a plain PostgreSQL type name such as uuid, integer or text.",
                nameof(tenantColumnType)
            );
        }

        // Validated above; '' handles a pooled connection where the variable was set by an earlier transaction
        var currentTenant = $"NULLIF(current_setting('{sessionVariable}', true), '')::{tenantColumnType}";

        var statements = new List<Sql>(5)
        {
            $"ALTER TABLE {Sql.Id(table)} ENABLE ROW LEVEL SECURITY",
            $"ALTER TABLE {Sql.Id(table)} FORCE ROW LEVEL SECURITY",
            $"DROP POLICY IF EXISTS {Sql.Id(policyName)} ON {Sql.Id(table)}",
            $"CREATE POLICY {Sql.Id(policyName)} ON {Sql.Id(table)} USING ({Sql.Id(tenantColumn)} = {Sql.Inject(currentTenant)}) WITH CHECK ({Sql.Id(tenantColumn)} = {Sql.Inject(currentTenant)})",
        };

        if (setColumnDefault)
        {
            statements.Add(
                $"ALTER TABLE {Sql.Id(table)} ALTER COLUMN {Sql.Id(tenantColumn)} SET DEFAULT {Sql.Inject(currentTenant)}"
            );
        }

        return statements.ToArray();
    }

    /// <summary>Executes the statements from <see cref="EnableTenantIsolation"/> in one batch.</summary>
    /// <example>
    /// <code>
    /// new FuncMigration("users tenant isolation", (db, ct) => db.EnableTenantIsolationAsync("users", cancellationToken: ct))
    /// </code>
    /// </example>
    public static async ValueTask EnableTenantIsolationAsync(
        this DbContext db,
        string table,
        string tenantColumn = "tenant_id",
        string tenantColumnType = "uuid",
        string sessionVariable = DefaultTenantVariable,
        bool setColumnDefault = true,
        string policyName = "tenant_isolation",
        CancellationToken cancellationToken = default
    )
    {
        var statements = EnableTenantIsolation(
            table,
            tenantColumn,
            tenantColumnType,
            sessionVariable,
            setColumnDefault,
            policyName
        );
        await db.Batch(statements.Select(db.NonQuery), cancellationToken).ConfigureAwait(false);
    }

    [GeneratedRegex(@"^[a-z_][a-z0-9_]*(\.[a-z_][a-z0-9_]*)+$")]
    private static partial Regex SessionVariableRegex();

    [GeneratedRegex(@"^[a-zA-Z_][a-zA-Z0-9_]*( [a-zA-Z_][a-zA-Z0-9_]*)*$")]
    private static partial Regex TypeNameRegex();
}
