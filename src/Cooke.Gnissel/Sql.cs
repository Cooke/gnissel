using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Cooke.Gnissel;

/// <summary>
/// SQL text with parameters, written as an interpolated string. Every interpolated value becomes a database
/// parameter (never text), so <c>$"SELECT * FROM users WHERE name = {name}"</c> is safe from SQL injection.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>{value}</c>: a parameter.</item>
/// <item><c>{value:jsonb}</c>: a parameter with an explicit database type name.</item>
/// <item><c>{Sql.Id("users")}</c>: a quoted identifier (table or column name).</item>
/// <item><c>{otherSql}</c>: another <see cref="Sql"/> value is composed into this one, keeping its parameters.
/// Null and <see cref="Empty"/> add nothing.</item>
/// <item><c>{Sql.Inject(text)}</c>: raw SQL text. Never pass user input.</item>
/// </list>
/// A plain <c>string</c> cannot be passed where <see cref="Sql"/> is expected; use an interpolated string
/// (<c>$"..."</c>) or, for trusted dynamic SQL, <c>$"{Sql.Inject(text)}"</c>.
/// <para>
/// Dynamic SQL is composed with <see cref="And(IEnumerable{Sql})"/>, <see cref="Or(IEnumerable{Sql})"/>,
/// <see cref="Join(string, IEnumerable{Sql})"/> and <see cref="Empty"/>.
/// Values never change the text of a statement, but a condition that is left out does. The database (and
/// prepared statements) treat every different text as a statement of its own, so keep the number of
/// combinations small for statements that run often.
/// </para>
/// </remarks>
[InterpolatedStringHandler]
public class Sql
{
    private readonly List<Fragment> _fragments;

    public Sql()
    {
        _fragments = new List<Fragment>();
    }

    public Sql(int fragmentCapacity)
    {
        _fragments = new List<Fragment>(fragmentCapacity);
    }

    public Sql(int literalLength, int formattedCount)
    {
        // An interpolated string has at most one literal in front of, between and after each formatted value
        _fragments = new List<Fragment>(formattedCount * 2 + 1);
    }

    public IReadOnlyList<Fragment> Fragments => _fragments;

    public void AppendSql(Sql sql) => _fragments.AddRange(sql._fragments);

    public void AppendLiteral(string s) => _fragments.Add(new Literal(s));

    /// <summary>Creates a quoted identifier (table or column name) for use in an interpolated SQL string.</summary>
    public static Identifier Id(string identifier) => new(identifier);

    public void AppendIdentifier(string identifier) => _fragments.Add(new Identifier(identifier));

    public readonly record struct Raw(string Value);

    /// <summary>
    /// Injects raw SQL text. The text is not escaped or parameterized: never pass user input.
    /// </summary>
    public static Raw Inject(string raw) => new(raw);

    public void AppendFormatted(Raw raw) => _fragments.Add(new Literal(raw.Value));

    public void AppendFormatted(Identifier identifier) => _fragments.Add(identifier);

    /// <summary>Composes another SQL value into this one, keeping its parameters.</summary>
    /// <param name="sql">The SQL to add. Null adds nothing.</param>
    public void AppendFormatted(Sql? sql)
    {
        if (sql is not null)
        {
            AppendSql(sql);
        }
    }

    public void AppendFormatted<T>(T t) => AppendParameter(t);

    public void AppendFormatted<T>(T t, string? format) =>
        _fragments.Add(new Parameter<T>(t, format));

    public void AppendParameter<T>(T t) => _fragments.Add(new Parameter<T>(t, null));

    public void AppendParameter(Type type, object? value) =>
        _fragments.Add(new RuntimeTypedParameter(type, value, null));

    public void AppendParameter(Parameter parameter) => _fragments.Add(parameter);

    public void AppendDbParameter(DbParameter dbParameter) =>
        _fragments.Add(new DbParameterContainer(dbParameter));

    /// <summary>
    /// Adds a fragment. Adapters can define their own fragments (for example <c>Sql.Unnest(rows)</c> in
    /// <c>Cooke.Gnissel.Npgsql</c>); an adapter that does not know a fragment refuses to render it.
    /// </summary>
    public void AppendFragment(Fragment fragment) =>
        _fragments.Add(fragment ?? throw new ArgumentNullException(nameof(fragment)));


    /// <summary>
    /// SQL without any text, for the branch that adds nothing:
    /// <c>{(onlyActive ? $"AND active" : Sql.Empty)}</c>.
    /// </summary>
    public static Sql Empty => new(0);

    // The params overloads take arrays: with params IEnumerable<Sql> the compiler warns (CS8620) for every
    // interpolated string that is passed directly.

    /// <summary>
    /// Combines conditions with <c>AND</c>, each in parentheses. Null and empty conditions are skipped.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without any condition the result is <c>TRUE</c>: <c>WHERE {Sql.And(filters)}</c> then matches every row.
    /// Check that there is a condition before using it in an <c>UPDATE</c> or <c>DELETE</c>.
    /// </para>
    /// <para>
    /// <b>Prepared statements:</b> each combination of conditions is a different statement text, up to 2^n
    /// for n optional conditions, and each text that is repeated takes one of the prepared statements of a
    /// connection. Add the conditions in a fixed order, and use one fixed text for statements that run often.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// List&lt;Sql&gt; filters = [];
    /// if (name is not null) filters.Add($"name = {name}");
    /// if (minAge is not null) filters.Add($"age >= {minAge}");
    /// var users = db.Query&lt;User&gt;($"SELECT * FROM users WHERE {Sql.And(filters)}");
    /// </code>
    /// </example>
    public static Sql And(IEnumerable<Sql?> conditions) => Combine(" AND ", "TRUE", conditions);

    /// <inheritdoc cref="And(IEnumerable{Sql})"/>
    public static Sql And(params Sql?[] conditions) => Combine(" AND ", "TRUE", conditions);

    /// <summary>
    /// Combines conditions with <c>OR</c>, each in parentheses. Null and empty conditions are skipped.
    /// </summary>
    /// <remarks>
    /// Without any condition the result is <c>FALSE</c>: no row matches. For a list of values use one array
    /// parameter, <c>id = ANY({ids})</c> in PostgreSQL, instead of one condition per value. The text is then the
    /// same for any number of values. See <see cref="And(IEnumerable{Sql})"/> about prepared statements.
    /// </remarks>
    public static Sql Or(IEnumerable<Sql?> conditions) => Combine(" OR ", "FALSE", conditions);

    /// <inheritdoc cref="Or(IEnumerable{Sql})"/>
    public static Sql Or(params Sql?[] conditions) => Combine(" OR ", "FALSE", conditions);

    /// <summary>
    /// Joins SQL with a separator, for example the assignments of an <c>UPDATE</c> or the columns of an
    /// <c>ORDER BY</c>. Null and empty parts are skipped; without any part the result is empty.
    /// </summary>
    /// <remarks>
    /// Do not join one parameter per value for a list of values (<c>IN ($1, $2, ...)</c>): every length is a
    /// different statement text. Use one array parameter, <c>id = ANY({ids})</c> in PostgreSQL. See
    /// <see cref="And(IEnumerable{Sql})"/> about prepared statements.
    /// </remarks>
    /// <param name="separator">Raw SQL text, usually <c>", "</c>. Never pass user input.</param>
    /// <param name="parts">The SQL to join.</param>
    /// <example>
    /// <code>await db.NonQuery($"UPDATE users SET {Sql.Join(", ", assignments)} WHERE id = {id}");</code>
    /// </example>
    public static Sql Join([ConstantExpected] string separator, IEnumerable<Sql?> parts)
    {
        ArgumentNullException.ThrowIfNull(separator);
        ArgumentNullException.ThrowIfNull(parts);
        var result = new Sql();
        var first = true;
        foreach (var part in parts)
        {
            if (part is null || part.IsEmpty)
            {
                continue;
            }

            if (!first)
            {
                result.AppendLiteral(separator);
            }

            result.AppendSql(part);
            first = false;
        }

        return result;
    }

    /// <inheritdoc cref="Join(string, IEnumerable{Sql})"/>
    public static Sql Join([ConstantExpected] string separator, params Sql?[] parts) =>
        Join(separator, (IEnumerable<Sql?>)parts);

    private static Sql Combine(string separator, string whenEmpty, IEnumerable<Sql?> conditions)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        var result = new Sql();
        foreach (var condition in conditions)
        {
            if (condition is null || condition.IsEmpty)
            {
                continue;
            }

            result.AppendLiteral(result._fragments.Count == 0 ? "(" : separator + "(");
            result.AppendSql(condition);
            result.AppendLiteral(")");
        }

        if (result._fragments.Count == 0)
        {
            result.AppendLiteral(whenEmpty);
        }

        return result;
    }

    private bool IsEmpty =>
        _fragments.TrueForAll(x => x is Literal { Value: var text } && string.IsNullOrWhiteSpace(text));

    public abstract record Fragment;

    public sealed record Literal(string Value) : Fragment;

    public sealed record Identifier(string Value) : Fragment;

    public abstract record Parameter : Fragment
    {
        public abstract void WriteParameter(ISqlParameterWriter writer);
    }

    public sealed record Parameter<T>(T Value, string? Format) : Parameter
    {
        public override void WriteParameter(ISqlParameterWriter writer) =>
            writer.Write(Value, Format);
    }

    public sealed record RuntimeTypedParameter(Type Type, object? Value, string? Format) : Parameter
    {
        public override void WriteParameter(ISqlParameterWriter writer) =>
            writer.Write(Type, Value, Format);
    }

    public sealed record DbParameterContainer(DbParameter Value) : Fragment;
}

public interface ISqlParameterWriter
{
    void Write<T>(T value, string? dbType = null);

    void Write(Type type, object? value, string? dbType = null);
}
