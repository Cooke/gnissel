namespace Cooke.Gnissel;

/// <summary>
/// A database session variable (in PostgreSQL: a custom setting such as <c>app.tenant_id</c>) that is
/// applied transaction-locally in front of every statement executed through a <see cref="DbOptions"/>
/// configured with <see cref="DbOptions.WithSessionVariables(SessionVariable[])"/>.
/// The primary use case is row level security (RLS) in multi-tenant applications, where policies read the
/// value with <c>current_setting('app.tenant_id', true)</c>.
/// </summary>
/// <param name="Name">The setting name, for example <c>app.tenant_id</c>. Sent as a parameter, never inlined.</param>
/// <param name="Value">The setting value. Sent as a parameter, never inlined.</param>
public readonly record struct SessionVariable(string Name, string Value)
{
    public static implicit operator SessionVariable((string Name, string Value) tuple) =>
        new(tuple.Name, tuple.Value);
}
