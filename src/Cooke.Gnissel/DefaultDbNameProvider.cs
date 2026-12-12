namespace Cooke.Gnissel;

public class DefaultDbNameProvider : IDbNameProvider
{
    public string ToColumnName(string memberName) => memberName;

    public string ToTableName(string typeName) => typeName + "s";

    /// <summary>
    /// When true, the columns of a nested object are prefixed with the name of the member holding it:
    /// <c>User.Address.Street</c> maps to <c>AddressStreet</c>. The default (false) maps it to <c>Street</c>.
    /// </summary>
    public bool PrefixNestedColumns { get; init; }

    public string CombineColumnNames(string parentMemberColumnName, string childMemberColumnName) =>
        PrefixNestedColumns
            ? parentMemberColumnName + childMemberColumnName
            : childMemberColumnName;
}
