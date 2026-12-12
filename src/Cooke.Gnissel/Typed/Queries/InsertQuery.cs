using System.Data.Common;
using System.Runtime.CompilerServices;
using Cooke.Gnissel.Queries;

namespace Cooke.Gnissel.Typed.Queries;

public interface IInsertQuery
{
    ITable Table { get; }

    IReadOnlyCollection<IColumn> Columns { get; }

    IReadOnlyCollection<RowParameters> Rows { get; }
}

public record RowParameters(IReadOnlyCollection<DbParameter> Parameters);

public class InsertQuery<T>(
    Table<T> table,
    IReadOnlyCollection<Column<T>> columns,
    DbOptions options,
    IReadOnlyCollection<RowParameters> rows
) : IInsertQuery, INonQuery
{
    public ITable Table { get; } = table;

    public IReadOnlyCollection<IColumn> Columns { get; } = columns;

    public IReadOnlyCollection<RowParameters> Rows { get; } = rows;

    public ValueTaskAwaiter<int> GetAwaiter()
    {
        return ExecuteAsync().GetAwaiter();
    }

    /// <summary>Executes the insert. Inserting zero rows is a no-op that returns 0.</summary>
    public ValueTask<int> ExecuteAsync(CancellationToken cancellationToken = default) =>
        Rows.Count == 0
            ? new ValueTask<int>(0)
            : new NonQuery(options, RenderedSql).ExecuteAsync(cancellationToken);

    public RenderedSql RenderedSql =>
        Rows.Count == 0
            ? throw new InvalidOperationException(
                $"An insert into {Table.Name} without rows cannot be rendered as SQL. "
                    + "Leave it out of the batch/transaction when there is nothing to insert."
            )
            : options.RenderSql(options.DbAdapter.Generate(this));
}
