namespace Cooke.Gnissel;

/// <summary>Sets the column name of a property or constructor parameter.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class DbNameAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}
