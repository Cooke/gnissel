using System.Text;

namespace Cooke.Gnissel;

/// <summary>
/// Maps <c>UserName</c> to <c>user_name</c>. Acronyms are one word: <c>UserID</c> maps to <c>user_id</c> and
/// <c>HTTPServer</c> to <c>http_server</c>.
/// </summary>
public class SnakeCaseDbNameProvider : IDbNameProvider
{
    public string ToColumnName(string memberName) => GetSnakeCaseName(memberName);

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
        var sb = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            // A word starts at an upper case letter after a lower case letter or digit (UserName), and at the
            // last letter of an acronym that is followed by a word (HTTPServer)
            if (
                i > 0
                && char.IsUpper(c)
                && name[i - 1] != '_'
                && (!char.IsUpper(name[i - 1]) || i + 1 < name.Length && char.IsLower(name[i + 1]))
            )
            {
                sb.Append('_');
            }

            sb.Append(char.ToLowerInvariant(c));
        }

        return sb.ToString();
    }
}
