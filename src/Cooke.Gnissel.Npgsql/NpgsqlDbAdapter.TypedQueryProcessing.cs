using System.Linq.Expressions;
using Cooke.Gnissel.Typed;
using Cooke.Gnissel.Typed.Internals;
using Cooke.Gnissel.Typed.Queries;

namespace Cooke.Gnissel.Npgsql;

public partial class NpgsqlDbAdapter
{
    public Sql Generate(IInsertQuery query)
    {
        var sql = new Sql(20 + query.Columns.Count * 4);
        sql.AppendLiteral("INSERT INTO ");
        sql.AppendIdentifier(query.Table.Name);
        sql.AppendLiteral(" (");
        var firstColumn = true;
        foreach (var column in query.Columns)
        {
            if (!firstColumn)
                sql.AppendLiteral(", ");
            sql.AppendIdentifier(column.Name);
            firstColumn = false;
        }

        sql.AppendLiteral(") VALUES ");
        bool firstRow = true;
        foreach (var row in query.Rows)
        {
            if (!firstRow)
            {
                sql.AppendLiteral(", ");
            }

            firstRow = false;

            sql.AppendLiteral("(");
            var firstParam = true;
            foreach (var par in row.Parameters)
            {
                if (!firstParam)
                {
                    sql.AppendLiteral(", ");
                }

                sql.AppendDbParameter(par);
                firstParam = false;
            }

            sql.AppendLiteral(")");
        }

        return sql;
    }

    public Sql Generate(IDeleteQuery query, DbOptions dbOptions)
    {
        var sql = new Sql(100, 2);
        sql.AppendLiteral($"DELETE FROM ");
        sql.AppendIdentifier(query.Table.Name);

        if (query.Condition != null)
        {
            sql.AppendLiteral(" WHERE ");
            RenderExpression(query.Condition, sql, new RenderOptions { DbOptions = dbOptions });
        }

        return sql;
    }

    public Sql Generate(IUpdateQuery query, DbOptions dbOptions)
    {
        var sql = new Sql(100, 2);
        sql.AppendLiteral("UPDATE ");
        sql.AppendIdentifier(query.Table.Name);

        sql.AppendLiteral(" SET ");

        var first = true;
        foreach (var setter in query.Setters)
        {
            if (!first)
            {
                sql.AppendLiteral(", ");
            }

            sql.AppendIdentifier(setter.Column.Name);
            sql.AppendLiteral(" = ");

            switch (setter)
            {
                case ExpressionSetter expressionSetter:
                    RenderExpression(
                        expressionSetter.Value,
                        sql,
                        new RenderOptions { DbOptions = dbOptions }
                    );
                    break;
                case ValueSetter valueSetter:
                    valueSetter.AppendParameter(sql);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(setter));
            }

            first = false;
        }

        if (query.Condition != null)
        {
            sql.AppendLiteral(" WHERE ");
            RenderExpression(query.Condition, sql, new RenderOptions { DbOptions = dbOptions });
        }

        return sql;
    }

    public Sql Generate(ExpressionQuery query, DbOptions dbOptions)
    {
        var tableSource = query.TableSource;
        var joins = query.Joins;
        var selector = query.Selector;
        var options = new RenderOptions()
        {
            QualifyColumns = query.Joins.Any(),
            DbOptions = dbOptions,
        };

        var sql = new Sql(100, 2);

        sql.AppendLiteral("SELECT ");
        if (selector == null)
        {
            var index = 0;
            foreach (var column in query.TableSource.Table.Columns)
            {
                if (index > 0)
                {
                    sql.AppendLiteral(", ");
                }

                RenderSelectColumn(sql, column, query.TableSource);

                index++;
            }

            // Select joins tables
            foreach (var join in joins)
            {
                foreach (var column in join.TableSource.Table.Columns)
                {
                    sql.AppendLiteral(", ");
                    RenderSelectColumn(sql, column, join.TableSource);
                }
            }
        }
        else
        {
            RenderExpression(selector, sql, options);
        }

        sql.AppendLiteral(" FROM ");
        AppendTableSource(tableSource);

        if (joins.Any())
        {
            foreach (var join in joins)
            {
                sql.AppendLiteral(
                    join.Type switch
                    {
                        JoinType.Default => " JOIN ",
                        JoinType.Left => " LEFT JOIN ",
                        JoinType.Right => " RIGHT JOIN ",
                        JoinType.Full => " FULL JOIN ",
                        JoinType.Cross => " CROSS JOIN ",
                        _ => throw new NotSupportedException("Join type not supported"),
                    }
                );
                AppendTableSource(join.TableSource);

                if (join.Condition != null)
                {
                    sql.AppendLiteral($" ON ");
                    RenderExpression(join.Condition, sql, options);
                }
            }
        }

        if (query.Conditions.Any())
        {
            sql.AppendLiteral(" WHERE ");
            bool first = true;
            foreach (var queryCondition in query.Conditions)
            {
                if (!first)
                {
                    sql.AppendLiteral(" AND ");
                }

                RenderExpression(queryCondition, sql, options);
                first = false;
            }
        }

        if (query.Groupings.Any())
        {
            sql.AppendLiteral(" GROUP BY ");
            bool first = true;
            foreach (var groupBy in query.Groupings)
            {
                if (!first)
                {
                    sql.AppendLiteral(", ");
                }
                first = false;

                RenderExpression(groupBy, sql, options);
            }
        }

        if (query.OrderBys.Any())
        {
            sql.AppendLiteral(" ORDER BY ");
            bool first = true;
            foreach (var by in query.OrderBys)
            {
                if (!first)
                {
                    sql.AppendLiteral(", ");
                }
                first = false;

                RenderExpression(by.Expression, sql, options);

                if (by.Descending)
                {
                    sql.AppendLiteral(" DESC");
                }
            }
        }

        if (query.Limit != null)
        {
            sql.AppendLiteral(" LIMIT ");
            sql.AppendLiteral(query.Limit.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return sql;

        void AppendTableSource(TableSource source)
        {
            sql.AppendIdentifier(source.Table.Name);
            if (source.Alias != null)
            {
                sql.AppendLiteral($" AS ");
                sql.AppendIdentifier(source.Alias);
            }
        }
    }

    private void RenderSelectColumn(Sql sql, IColumn column, TableSource tableSource)
    {
        sql.AppendIdentifier(tableSource.AliasOrName);
        sql.AppendLiteral(".");
        sql.AppendIdentifier(column.Name);

        var parameterColumnName = column.Name;

        if (column.Name != parameterColumnName)
        {
            sql.AppendLiteral($" AS ");
            sql.AppendIdentifier(parameterColumnName);
        }
    }
}
