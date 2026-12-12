using System.Text;

namespace Cooke.Gnissel;

public class SnakeCaseDbNameProvider : IDbNameProvider
{
    public string ToColumnName(string memberName) => GetSnakeCaseName(memberName);

    public string ToTableName(string typeName) => GetSnakeCaseName(typeName) + "s";

    /// <summary>
    /// When true, the columns of a nested object are prefixed with the column name of the member holding it:
    /// <c>User.Address.Street</c> maps to <c>address_street</c>. The default (false) maps it to <c>street</c>.
    /// </summary>
    public bool PrefixNestedColumns { get; init; }

    public string CombineColumnNames(string parentMemberColumnName, string childMemberColumnName) =>
        PrefixNestedColumns
            ? parentMemberColumnName + "_" + childMemberColumnName
            : childMemberColumnName;

    private static string GetSnakeCaseName(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name)
        {
            if (char.IsUpper(c))
            {
                if (sb.Length > 0)
                {
                    sb.Append('_');
                }

                sb.Append(char.ToLower(c));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }
}
