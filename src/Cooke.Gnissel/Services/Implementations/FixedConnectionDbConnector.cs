using System.Data.Common;

namespace Cooke.Gnissel.Services.Implementations;

/// <summary>
/// Executes every statement on one given connection, optionally enlisted in a transaction. The connector
/// does not own the connection: it never opens, closes or disposes it.
/// </summary>
public sealed class FixedConnectionDbConnector(
    DbConnection connection,
    IDbAdapter adapter,
    DbTransaction? transaction = null
) : IDbConnector
{
    public DbConnection Connection => connection;

    public DbTransaction? Transaction => transaction;

    public bool IsInTransaction => transaction != null;

    public DbCommand CreateCommand()
    {
        var cmd = adapter.CreateCommand();
        cmd.Connection = connection;
        cmd.Transaction = transaction;
        return cmd;
    }

    public DbBatch CreateBatch()
    {
        var batch = connection.CreateBatch();
        batch.Transaction = transaction;
        return batch;
    }

    public DbConnection CreateConnection() =>
        throw new InvalidOperationException(
            "A fixed connection connector cannot create new connections. Statements executed through this context already share one connection; use the original (non-transaction) DbContext to get a separate connection."
        );
}
