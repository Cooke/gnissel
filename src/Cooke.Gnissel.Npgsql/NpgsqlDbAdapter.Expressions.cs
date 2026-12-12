using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using Cooke.Gnissel.Typed;
using Cooke.Gnissel.Typed.Internals;
using Npgsql;

namespace Cooke.Gnissel.Npgsql;

public partial class NpgsqlDbAdapter
{
    private record RenderOptions
    {
        public bool QualifyColumns { get; init; }

        public required DbOptions DbOptions { get; init; }
    }

    private void RenderExpression(Expression expression, Sql sql, RenderOptions options)
    {
        switch (expression)
        {
            case BinaryExpression { NodeType: ExpressionType.Coalesce } coalesce:
                sql.AppendLiteral("COALESCE(");
                RenderExpression(coalesce.Left, sql, options);
                sql.AppendLiteral(", ");
                RenderExpression(coalesce.Right, sql, options);
                sql.AppendLiteral(")");
                return;

            case BinaryExpression binaryExpression:
                RenderBinaryExpression(binaryExpression, sql, options);
                return;

            case ConstantExpression constExp:
                sql.AppendParameter(constExp.Type, constExp.Value);
                return;

            case MethodCallExpression methodCallExpression:
                RenderMethodCall(methodCallExpression, sql, options);
                return;

            case MemberExpression memberExpression:
                RenderMember(memberExpression, sql, options);
                return;

            // A row independent value such as new DateTime(2020, 1, 1) or new Guid("...") is a parameter
            case NewExpression { Members: null } valueExpression
                when valueExpression.Type.Namespace == "System"
                    && !valueExpression.Type.Name.StartsWith("ValueTuple", StringComparison.Ordinal)
                    && !ContainsTable(valueExpression):
                sql.AppendParameter(valueExpression.Type, Evaluate(valueExpression));
                return;

            case NewExpression newExpression:
                RenderNew(newExpression, sql, options);
                return;

            case UnaryExpression { NodeType: ExpressionType.Not } notExpression:
                sql.AppendLiteral("NOT (");
                RenderExpression(notExpression.Operand, sql, options);
                sql.AppendLiteral(")");
                return;

            case UnaryExpression
            {
                NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked
            } convertExpression:
                if (ContainsTable(convertExpression))
                {
                    RenderExpression(convertExpression.Operand, sql, options);
                }
                else
                {
                    sql.AppendParameter(convertExpression.Type, Evaluate(convertExpression));
                }
                return;

            default:
                if (!ContainsTable(expression))
                {
                    sql.AppendParameter(expression.Type, Evaluate(expression));
                    return;
                }

                throw NotSupported(expression);
        }
    }

    private void RenderBinaryExpression(BinaryExpression binary, Sql sql, RenderOptions options)
    {
        var (left, right) = Coercion(binary.Left, binary.Right);

        if (binary.NodeType is ExpressionType.Equal or ExpressionType.NotEqual)
        {
            var leftIsNull = IsNullValue(left);
            var rightIsNull = IsNullValue(right);
            if (leftIsNull || rightIsNull)
            {
                sql.AppendLiteral("(");
                if (leftIsNull && rightIsNull)
                {
                    sql.AppendLiteral(binary.NodeType == ExpressionType.Equal ? "TRUE" : "FALSE");
                }
                else
                {
                    RenderExpression(leftIsNull ? right : left, sql, options);
                    sql.AppendLiteral(
                        binary.NodeType == ExpressionType.Equal ? " IS NULL" : " IS NOT NULL"
                    );
                }

                sql.AppendLiteral(")");
                return;
            }
        }

        // Always parenthesize so that C# precedence is preserved, e.g. (a || b) && c
        sql.AppendLiteral("(");
        RenderExpression(left, sql, options);
        sql.AppendLiteral(" ");
        sql.AppendLiteral(RenderBinaryOperator(binary));
        sql.AppendLiteral(" ");
        RenderExpression(right, sql, options);
        sql.AppendLiteral(")");
    }

    private void RenderMember(MemberExpression memberExpression, Sql sql, RenderOptions options)
    {
        if (!ContainsTable(memberExpression))
        {
            sql.AppendParameter(memberExpression.Type, Evaluate(memberExpression));
            return;
        }

        // Nullable<T>.Value / .HasValue on a column
        if (
            memberExpression.Expression is { } inner
            && Nullable.GetUnderlyingType(inner.Type) != null
        )
        {
            switch (memberExpression.Member.Name)
            {
                case "Value":
                    RenderExpression(inner, sql, options);
                    return;
                case "HasValue":
                    sql.AppendLiteral("(");
                    RenderExpression(inner, sql, options);
                    sql.AppendLiteral(" IS NOT NULL)");
                    return;
            }
        }

        var memberChain = new List<MemberInfo>(2);
        Expression? current = memberExpression;
        while (current is MemberExpression member)
        {
            memberChain.Insert(0, member.Member);
            current = member.Expression;
        }

        if (current is not TableExpression tableExpression)
        {
            throw NotSupported(memberExpression);
        }

        var source = tableExpression.TableSource;
        IColumn? column = null;
        foreach (var candidate in source.Table.Columns)
        {
            if (candidate.MemberChain.SequenceEqual(memberChain))
            {
                column = candidate;
                break;
            }
        }

        if (column is null)
        {
            throw new NotSupportedException(
                $"'{memberExpression}' does not map to a single column of table \"{source.Table.Name}\". Only members that are mapped to one column can be used in typed queries; use a raw SQL query (db.Query<T>($\"...\")) for anything else."
            );
        }

        if (options.QualifyColumns)
        {
            sql.AppendIdentifier(source.AliasOrName);
            sql.AppendLiteral(".");
        }

        sql.AppendIdentifier(column.Name);
    }

    private void RenderNew(NewExpression newExpression, Sql sql, RenderOptions options)
    {
        var newTypeReader = options.DbOptions.GetReader(newExpression.Type);
        if (newTypeReader.ReadDescriptors.Length < newExpression.Arguments.Count)
        {
            throw new InvalidOperationException(
                $"The reader for {newExpression.Type} cannot be used together with the constructor with {newExpression.Arguments.Count} arguments."
            );
        }

        for (var index = 0; index < newExpression.Arguments.Count; index++)
        {
            if (index > 0)
            {
                sql.AppendLiteral(", ");
            }

            RenderExpression(newExpression.Arguments[index], sql, options);
            sql.AppendLiteral(" AS ");
            sql.AppendIdentifier(
                newTypeReader.ReadDescriptors[index] switch
                {
                    NameReadDescriptor nameReadDescriptor => nameReadDescriptor.Name,
                    NextOrdinalReadDescriptor => "Value",
                    _ => throw new ArgumentOutOfRangeException(),
                }
            );
        }
    }

    private void RenderMethodCall(MethodCallExpression call, Sql sql, RenderOptions options)
    {
        if (call.Method.DeclaringType == typeof(Db))
        {
            sql.AppendLiteral(call.Method.Name.ToUpperInvariant());
            sql.AppendLiteral("(");
            if (call.Arguments.Count > 0)
            {
                RenderExpression(call.Arguments.Single(), sql, options);
            }
            else
            {
                sql.AppendLiteral("*");
            }

            sql.AppendLiteral(")");
            return;
        }

        if (!ContainsTable(call))
        {
            sql.AppendParameter(call.Type, Evaluate(call));
            return;
        }

        // column.StartsWith(value) / EndsWith / Contains => LIKE with an escaped pattern
        if (
            call.Method.DeclaringType == typeof(string)
            && call.Method.Name is "StartsWith" or "EndsWith" or "Contains"
            && call is { Object: { } target, Arguments.Count: 1 }
            && call.Arguments[0].Type == typeof(string)
            && !ContainsTable(call.Arguments[0])
        )
        {
            var value =
                (string?)Evaluate(call.Arguments[0])
                ?? throw new ArgumentNullException(
                    call.Method.Name,
                    $"The argument to {call.Method.Name} in a typed query must not be null."
                );
            var escaped = value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            var pattern = call.Method.Name switch
            {
                "StartsWith" => escaped + "%",
                "EndsWith" => "%" + escaped,
                _ => "%" + escaped + "%",
            };
            sql.AppendLiteral("(");
            RenderExpression(target, sql, options);
            sql.AppendLiteral(" LIKE ");
            sql.AppendParameter(typeof(string), pattern);
            sql.AppendLiteral(")");
            return;
        }

        // values.Contains(column) => column = ANY(@values)
        if (call.Method.Name == "Contains" && TryGetContainsOperands(call, out var values, out var item))
        {
            var elementType = Nullable.GetUnderlyingType(item.Type) ?? item.Type;
            if (!IsDirectParameterType(elementType) && !elementType.IsEnum)
            {
                throw new NotSupportedException(
                    $"Contains is only supported for collections of primitive values, strings, Guid and enums, not {item.Type}. Use a raw SQL query instead."
                );
            }

            var collection =
                (IEnumerable?)Evaluate(values)
                ?? throw new ArgumentNullException(
                    "Contains",
                    "The collection used with Contains in a typed query must not be null."
                );
            var elements = new List<object?>();
            foreach (var element in collection)
            {
                elements.Add(element);
            }

            var parameter = elementType.IsEnum
                ? CreateEnumArrayParameter(elementType, elements, options.DbOptions)
                : new NpgsqlParameter { Value = CreateArray(item.Type, elements) };

            sql.AppendLiteral("(");
            RenderExpression(item, sql, options);
            sql.AppendLiteral(" = ANY(");
            sql.AppendDbParameter(parameter);
            sql.AppendLiteral("))");
            return;
        }

        throw NotSupported(call);
    }

    private static Array CreateArray(Type elementType, IReadOnlyList<object?> elements)
    {
        var array = Array.CreateInstance(elementType, elements.Count);
        for (var i = 0; i < elements.Count; i++)
        {
            array.SetValue(elements[i], i);
        }

        return array;
    }

    /// <summary>
    /// Converts each enum value with the enum's object writer, so that the array is stored the same way as a single
    /// enum parameter (AsString: text[], AsInteger: integer[], AsIs: the enum itself, e.g. a mapped PostgreSQL enum).
    /// </summary>
    private static NpgsqlParameter CreateEnumArrayParameter(
        Type enumType,
        IReadOnlyList<object?> elements,
        DbOptions dbOptions
    )
    {
        var writer = dbOptions.GetWriter(enumType);
        var capture = new SingleValueCapture();
        var values = new List<object?>(elements.Count);
        foreach (var element in elements)
        {
            capture.Reset();
            writer.Write(element, capture);
            values.Add(capture.Value);
        }

        // An empty collection still needs the database type of the elements
        if (elements.Count == 0)
        {
            capture.Reset();
            writer.Write(Enum.ToObject(enumType, 0), capture);
        }

        var valueType = capture.Type!;
        var nonNullableValueType = Nullable.GetUnderlyingType(valueType) ?? valueType;
        var arrayElementType = values.Contains(null) && nonNullableValueType.IsValueType
            ? typeof(Nullable<>).MakeGenericType(nonNullableValueType)
            : nonNullableValueType;

        var parameter = new NpgsqlParameter { Value = CreateArray(arrayElementType, values) };
        if (capture.DbType is { } dbType)
        {
            parameter.DataTypeName = dbType + "[]";
        }

        return parameter;
    }

    private sealed class SingleValueCapture : IParameterWriter
    {
        private int _count;

        public Type? Type { get; private set; }

        public object? Value { get; private set; }

        public string? DbType { get; private set; }

        public void Reset() => _count = 0;

        public void Write<T>(T value, string? dbType = null)
        {
            if (++_count > 1)
            {
                throw new NotSupportedException(
                    $"Contains is only supported for values that are mapped to a single column, but {typeof(T)} is written as several."
                );
            }

            Type = typeof(T);
            Value = value;
            DbType = dbType;
        }
    }

    private static bool TryGetContainsOperands(
        MethodCallExpression call,
        out Expression values,
        out Expression item
    )
    {
        values = null!;
        item = null!;

        // Instance method: list.Contains(x.Id)
        if (call is { Object: { } instance, Arguments.Count: 1 })
        {
            (values, item) = (instance, call.Arguments[0]);
        }
        // Static extension: Enumerable.Contains(values, x.Id) / MemoryExtensions.Contains(span, x.Id).
        // For element types that are not IEquatable<T> (e.g. enums) C# binds array.Contains(x) to
        // MemoryExtensions.Contains(span, x, comparer: null); only the default comparer can be translated.
        else if (
            call is { Object: null, Arguments.Count: 2 }
            || (
                call is { Object: null, Arguments.Count: 3 }
                && !ContainsTable(call.Arguments[2])
                && Evaluate(call.Arguments[2]) is null
            )
        )
        {
            (values, item) = (call.Arguments[0], call.Arguments[1]);

            // C# 14 binds array.Contains(x) to MemoryExtensions.Contains(ReadOnlySpan<T>, T) through an implicit conversion
            if (
                values is MethodCallExpression { Method.Name: "op_Implicit", Arguments.Count: 1 } conversion
            )
            {
                values = conversion.Arguments[0];
            }
        }
        else
        {
            return false;
        }

        return !ContainsTable(values)
            && ContainsTable(item)
            && typeof(IEnumerable).IsAssignableFrom(values.Type);
    }

    private static NotSupportedException NotSupported(Expression expression) =>
        new(
            $"The expression '{expression}' ({expression.NodeType}) cannot be translated to SQL. "
                + "Typed queries support: comparisons (== != < <= > >=), && || !, + - * / %, ??, null checks, "
                + "string StartsWith/EndsWith/Contains, collection.Contains(column), Db.Count/Sum/Avg/Min/Max and values that do not depend on the row. "
                + "Use a raw SQL query (db.Query<T>($\"...\")) for anything else."
        );

    private (Expression left, Expression right) Coercion(Expression left, Expression right)
    {
        var (left1, right1) = CoerceInner(left, right);
        var (right2, left2) = CoerceInner(right1, left1);
        return (left2, right2);

        static (Expression operand1, Expression operand2) CoerceInner(
            Expression operand1,
            Expression operand2
        )
        {
            // The C# compiler converts enum comparisons to comparisons of the underlying integer type.
            // Convert the other side back to the enum so that the enum mapping (int/string/db enum) applies.
            if (
                operand1
                    is UnaryExpression
                    {
                        NodeType: ExpressionType.Convert,
                        Operand: { } operand1Value
                    }
                && (Nullable.GetUnderlyingType(operand1Value.Type) ?? operand1Value.Type)
                    is { IsEnum: true } enumType
                && !ContainsTable(operand2)
                && Evaluate(operand2) is { } operand2Value
                && !operand2Value.GetType().IsEnum
            )
            {
                return (operand1Value, Expression.Constant(Enum.ToObject(enumType, operand2Value), enumType));
            }

            return (operand1, operand2);
        }
    }

    private static bool IsNullValue(Expression expression) =>
        !ContainsTable(expression) && Evaluate(expression) is null;

    private static bool ContainsTable(Expression expression)
    {
        var finder = new TableExpressionFinder();
        finder.Visit(expression);
        return finder.Found;
    }

    private sealed class TableExpressionFinder : ExpressionVisitor
    {
        public bool Found { get; private set; }

        public override Expression? Visit(Expression? node) => Found ? node : base.Visit(node);

        protected override Expression VisitExtension(Expression node)
        {
            if (node is TableExpression)
            {
                Found = true;
            }

            return node;
        }
    }

    /// <summary>
    /// Evaluates an expression that does not depend on a table row. Closure fields and simple member chains
    /// are read with reflection; anything else is interpreted (never compiled to IL per query).
    /// </summary>
    private static object? Evaluate(Expression expression)
    {
        switch (expression)
        {
            case ConstantExpression constant:
                return constant.Value;

            case MemberExpression { Member: FieldInfo field } member:
            {
                var instance = member.Expression is null ? null : Evaluate(member.Expression);
                if (member.Expression is not null && instance is null)
                {
                    break;
                }

                return field.GetValue(instance);
            }

            case MemberExpression { Member: PropertyInfo property } member:
            {
                var instance = member.Expression is null ? null : Evaluate(member.Expression);
                if (member.Expression is not null && instance is null)
                {
                    break;
                }

                return property.GetValue(instance);
            }

            case UnaryExpression { NodeType: ExpressionType.Convert, Method: null } convert
                when (Nullable.GetUnderlyingType(convert.Type) ?? convert.Type)
                    == (Nullable.GetUnderlyingType(convert.Operand.Type) ?? convert.Operand.Type)
                    && (
                        Nullable.GetUnderlyingType(convert.Type) != null
                        || !convert.Type.IsValueType
                    ):
                // Nullable lifting and identity reference conversions are no-ops on boxed values
                return Evaluate(convert.Operand);
        }

        return Expression
            .Lambda<Func<object?>>(Expression.Convert(expression, typeof(object)))
            .Compile(preferInterpretation: true)();
    }

    private static string RenderBinaryOperator(BinaryExpression expression) =>
        expression.NodeType switch
        {
            ExpressionType.Equal => "=",
            ExpressionType.NotEqual => "<>",
            ExpressionType.GreaterThan => ">",
            ExpressionType.GreaterThanOrEqual => ">=",
            ExpressionType.LessThan => "<",
            ExpressionType.LessThanOrEqual => "<=",
            ExpressionType.AndAlso => "AND",
            ExpressionType.OrElse => "OR",
            ExpressionType.And => IsBoolean(expression) ? "AND" : "&",
            ExpressionType.Or => IsBoolean(expression) ? "OR" : "|",
            ExpressionType.Add or ExpressionType.AddChecked => expression.Type == typeof(string)
                ? "||"
                : "+",
            ExpressionType.Subtract or ExpressionType.SubtractChecked => "-",
            ExpressionType.Multiply or ExpressionType.MultiplyChecked => "*",
            ExpressionType.Divide => "/",
            ExpressionType.Modulo => "%",
            _ => throw NotSupported(expression),
        };

    private static bool IsBoolean(Expression expression) =>
        (Nullable.GetUnderlyingType(expression.Type) ?? expression.Type) == typeof(bool);
}
