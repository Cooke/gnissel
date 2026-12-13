using System.Data.Common;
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
/// <item><c>{otherSql}</c>: another <see cref="Sql"/> value is composed into this one, keeping its parameters.</item>
/// <item><c>{Sql.Inject(text)}</c>: raw SQL text. Never pass user input.</item>
/// </list>
/// A plain <c>string</c> cannot be passed where <see cref="Sql"/> is expected; use an interpolated string
/// (<c>$"..."</c>) or, for trusted dynamic SQL, <c>$"{Sql.Inject(text)}"</c>.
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
    public void AppendFormatted(Sql sql) => AppendSql(sql);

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
    /// Chooses between two pieces of SQL. Use it where a conditional expression would need a cast, because
    /// <c>condition ? $"a" : $"b"</c> is a <c>string</c> in C#:
    /// <c>$"SELECT * FROM users WHERE {Sql.When(onlyActive, $"active", $"true")}"</c>.
    /// </summary>
    /// <param name="condition">Which piece to use.</param>
    /// <param name="whenTrue">The SQL used when <paramref name="condition"/> is true.</param>
    /// <param name="whenFalse">The SQL used otherwise; nothing when omitted.</param>
    public static Sql When(bool condition, Sql whenTrue, Sql? whenFalse = null) =>
        condition ? whenTrue : whenFalse ?? new Sql(0);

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
