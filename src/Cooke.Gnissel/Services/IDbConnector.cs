using System.Data.Common;

namespace Cooke.Gnissel.Services;

/// <summary>
/// Decides which connection statements are executed on. The default connector takes a pooled connection per
/// statement; <see cref="Implementations.FixedConnectionDbConnector"/> pins all statements to one connection
/// (used for transactions).
/// </summary>
public interface IDbConnector
{
    DbCommand CreateCommand();

    DbBatch CreateBatch();

    /// <summary>Creates a new, unopened connection that the caller owns and must dispose.</summary>
    DbConnection CreateConnection();

    /// <summary>
    /// True when all statements already run on one connection inside a transaction. Transactions started on
    /// such a connector join the existing transaction instead of opening a new connection.
    /// </summary>
    bool IsInTransaction => false;
}
