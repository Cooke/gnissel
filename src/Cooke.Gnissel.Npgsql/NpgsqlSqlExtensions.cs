using System.Data.Common;
using System.Text;
using Npgsql;

namespace Cooke.Gnissel.Npgsql;

/// <summary>PostgreSQL specific SQL fragments.</summary>
public static class NpgsqlSqlExtensions
{
    extension(Sql)
    {
        /// <summary>
        /// Turns rows into a table in the statement: <c>unnest($1, $2, ...) AS rows (column, ...)</c> with one array
        /// parameter per column. The columns are written by the generated writer of <typeparamref name="T"/>, in the
        /// order of its members and named by the name provider. One statement inserts any number of rows, and unlike
        /// COPY it works with row level security, <c>ON CONFLICT</c> and <c>RETURNING</c>.
        /// </summary>
        /// <example>
        /// <code>
        /// await db.NonQuery($"INSERT INTO users (id, name, email) SELECT * FROM {Sql.Unnest(users)}");
        ///
        /// await db.NonQuery(
        ///     $"""
        ///     INSERT INTO users (id, name, tenant_id)
        ///     SELECT r.id, r.name, {tenantId} FROM {Sql.Unnest(users, "r")}
        ///     ON CONFLICT (id) DO UPDATE SET name = excluded.name
        ///     """
        /// );
        /// </code>
        /// </example>
        /// <param name="rows">The rows. They are read when the statement is created.</param>
        /// <param name="alias">The name of the table in the statement.</param>
        public static Sql Unnest<T>(IEnumerable<T> rows, string alias = "rows")
        {
            ArgumentNullException.ThrowIfNull(rows);
            ArgumentException.ThrowIfNullOrWhiteSpace(alias);
            var sql = new Sql(1);
            sql.AppendFragment(new UnnestFragment<T>(rows, alias));
            return sql;
        }
    }
}

/// <summary>A fragment rendered by <see cref="NpgsqlDbAdapter"/> itself.</summary>
internal abstract record NpgsqlFragment : Sql.Fragment
{
    public abstract void Render(StringBuilder sb, List<DbParameter> parameters, DbOptions options);
}

internal sealed record UnnestFragment<T>(IEnumerable<T> Rows, string Alias) : NpgsqlFragment
{
    public override void Render(StringBuilder sb, List<DbParameter> parameters, DbOptions options)
    {
        var writer = options.GetWriter<T>();
        var columns = new ColumnCollector(Rows.TryGetNonEnumeratedCount(out var count) ? count : 16);
        var any = false;
        foreach (var row in Rows)
        {
            writer.Write(row, columns);
            columns.EndRow();
            any = true;
        }

        if (!any)
        {
            // The column types are still needed: an empty row (all values null or default) gives them
            writer.Write(default!, columns);
            columns.Clear();
        }

        var descriptors = writer.WriteDescriptors;
        if (descriptors.Length != columns.Count)
        {
            throw new InvalidOperationException(
                $"The writer of {typeof(T)} describes {descriptors.Length} column(s) but writes {columns.Count} value(s) per row."
            );
        }

        sb.Append("unnest(");
        for (var i = 0; i < columns.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            NpgsqlDbAdapter.AppendPlaceholder(sb, parameters.Count + 1);
            parameters.Add(columns.CreateParameter(i));
        }

        sb.Append(") AS ");
        NpgsqlDbAdapter.AppendIdentifier(sb, Alias);
        sb.Append(" (");
        for (var i = 0; i < descriptors.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            // A single value (rows of int, a wrapper type) has no member name
            NpgsqlDbAdapter.AppendIdentifier(
                sb,
                descriptors[i] is ColumnWriteDescriptor { Name: var name } ? name : "value"
            );
        }

        sb.Append(')');
    }

    /// <summary>Collects the values of every row into one list per column.</summary>
    private sealed class ColumnCollector(int capacity) : IParameterWriter
    {
        private readonly List<Column> _columns = [];
        private int _index;
        private bool _first = true;

        public int Count => _columns.Count;

        public void Write<TValue>(TValue value, string? dbType = null)
        {
            if (_first)
            {
                _columns.Add(new Column<TValue>(dbType, capacity));
            }

            if (_index >= _columns.Count || _columns[_index] is not Column<TValue> column)
            {
                throw new InvalidOperationException(
                    $"The writer of {typeof(T)} wrote a different set of values for one of the rows."
                );
            }

            column.Add(value);
            _index++;
        }

        public void EndRow()
        {
            if (_index != _columns.Count)
            {
                throw new InvalidOperationException(
                    $"The writer of {typeof(T)} wrote a different number of values for one of the rows."
                );
            }

            _index = 0;
            _first = false;
        }

        public void Clear()
        {
            foreach (var column in _columns)
            {
                column.Clear();
            }

            _index = 0;
        }

        public DbParameter CreateParameter(int index) => _columns[index].CreateParameter();
    }

    private abstract class Column
    {
        public abstract DbParameter CreateParameter();

        public abstract void Clear();
    }

    private sealed class Column<TValue>(string? dbType, int capacity) : Column
    {
        // Filled directly when the number of rows is known, so that the array is not copied
        private TValue[] _values = new TValue[Math.Max(capacity, 1)];
        private int _count;

        public void Add(TValue value)
        {
            if (_count == _values.Length)
            {
                Array.Resize(ref _values, _values.Length * 2);
            }

            _values[_count++] = value;
        }

        public override DbParameter CreateParameter()
        {
            if (_values.Length != _count)
            {
                Array.Resize(ref _values, _count);
            }

            return new NpgsqlParameter<TValue[]>
            {
                TypedValue = _values,
                DataTypeName = dbType is null ? null : dbType + "[]",
            };
        }

        public override void Clear() => _count = 0;
    }
}
