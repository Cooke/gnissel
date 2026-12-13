using System.Data.Common;
using System.Globalization;
using System.Text;
using Npgsql;

namespace Cooke.Gnissel.Npgsql;

public partial class NpgsqlDbAdapter
{
    public RenderedSql RenderSql(Sql sql, DbOptions options)
    {
        var fragments = sql.Fragments;
        var estimatedQueryLength = 0;
        var numParameters = 0;
        for (var i = 0; i < fragments.Count; i++)
        {
            switch (fragments[i])
            {
                case Sql.Literal { Value: var s }:
                    estimatedQueryLength += s.Length;
                    break;
                case Sql.Parameter or Sql.DbParameterContainer:
                    estimatedQueryLength += 4;
                    numParameters++;
                    break;
                case Sql.Identifier { Value: var s }:
                    estimatedQueryLength += s.Length + 2;
                    break;
            }
        }

        var sb = new StringBuilder(estimatedQueryLength);
        var parameterWriter = new ParameterWriter(options, numParameters);
        for (var i = 0; i < fragments.Count; i++)
        {
            switch (fragments[i])
            {
                case Sql.Literal { Value: var s }:
                    sb.Append(s);
                    break;

                case Sql.Parameter p:
                    AppendPlaceholder(sb, parameterWriter.Parameters.Count + 1);
                    p.WriteParameter(parameterWriter);
                    break;

                case Sql.Identifier { Value: var identifier }:
                    AppendIdentifier(sb, identifier);
                    break;

                case Sql.DbParameterContainer p:
                    AppendPlaceholder(sb, parameterWriter.Parameters.Count + 1);
                    parameterWriter.Parameters.Add(p.Value);
                    break;

                case NpgsqlFragment fragment:
                    fragment.Render(sb, parameterWriter.Parameters, options);
                    break;

                default:
                    throw new NotSupportedException(
                        $"SQL fragment of type {fragments[i].GetType()} is not supported"
                    );
            }
        }

        return new RenderedSql(sb.ToString(), parameterWriter.Parameters.ToArray());
    }

    public RenderedSql RenderSessionVariables(IReadOnlyList<SessionVariable> variables)
    {
        // set_config(name, value, is_local: true) only lasts for the current transaction, so the setting can
        // never leak to another user of a pooled connection (also safe with PgBouncer transaction pooling).
        var sb = new StringBuilder("SELECT ", 8 + variables.Count * 28);
        var parameters = new DbParameter[variables.Count * 2];
        for (var i = 0; i < variables.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append("set_config(");
            AppendPlaceholder(sb, i * 2 + 1);
            sb.Append(", ");
            AppendPlaceholder(sb, i * 2 + 2);
            sb.Append(", true)");
            parameters[i * 2] = new NpgsqlParameter<string> { TypedValue = variables[i].Name };
            parameters[i * 2 + 1] = new NpgsqlParameter<string> { TypedValue = variables[i].Value };
        }

        return new RenderedSql(sb.ToString(), parameters);
    }

    public RenderedSql RenderTransactionMode(TransactionOptions options) =>
        new(
            (options.ReadOnly, options.Deferrable) switch
            {
                (true, true) => "SET TRANSACTION READ ONLY, DEFERRABLE",
                (true, false) => "SET TRANSACTION READ ONLY",
                (false, true) => "SET TRANSACTION DEFERRABLE",
                _ => throw new ArgumentException("The transaction has no access mode to set", nameof(options)),
            },
            []
        );

    internal static void AppendPlaceholder(StringBuilder sb, int position)
    {
        sb.Append('$');
        sb.Append(position.ToString(CultureInfo.InvariantCulture));
    }

    // Identifiers are always quoted: this handles reserved words (user, order), upper case and special characters.
    internal static void AppendIdentifier(StringBuilder sb, string identifier)
    {
        if (identifier.Contains('\0'))
        {
            throw new ArgumentException("Identifiers must not contain null characters.");
        }

        sb.Append('"');
        if (identifier.Contains('"'))
        {
            sb.Append(identifier.Replace("\"", "\"\""));
        }
        else
        {
            sb.Append(identifier);
        }

        sb.Append('"');
    }

    private static bool IsDirectParameterType(Type type) =>
        type == typeof(string)
        || type == typeof(int)
        || type == typeof(long)
        || type == typeof(bool)
        || type == typeof(Guid)
        || type == typeof(short)
        || type == typeof(double)
        || type == typeof(float)
        || type == typeof(decimal)
        || type == typeof(byte);

    private sealed class ParameterWriter(DbOptions options, int numParameters)
        : IParameterWriter,
            ISqlParameterWriter
    {
        private string? _dbTypeOverride;

        public List<DbParameter> Parameters { get; } = new(numParameters);

        // Called by object writers (generated code) for each database value
        void IParameterWriter.Write<T>(T value, string? dbType) =>
            Parameters.Add(options.CreateParameter(value, _dbTypeOverride ?? dbType));

        // Called for each parameter fragment: {value} or {value:dbType}
        void ISqlParameterWriter.Write<T>(T value, string? dbType)
        {
            _dbTypeOverride = dbType;
            try
            {
                options.GetWriter<T>().Write(value, this);
            }
            finally
            {
                _dbTypeOverride = null;
            }
        }

        void ISqlParameterWriter.Write(Type type, object? value, string? dbType)
        {
            if (IsDirectParameterType(Nullable.GetUnderlyingType(type) ?? type))
            {
                Parameters.Add(
                    new NpgsqlParameter { Value = value ?? DBNull.Value, DataTypeName = dbType }
                );
                return;
            }

            _dbTypeOverride = dbType;
            try
            {
                options.GetWriter(type).Write(value, this);
            }
            finally
            {
                _dbTypeOverride = null;
            }
        }
    }
}
