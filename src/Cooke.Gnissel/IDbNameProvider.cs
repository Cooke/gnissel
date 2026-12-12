namespace Cooke.Gnissel;

public interface IDbNameProvider
{
    string ToColumnName(string memberName);

    string CombineColumnNames(string parentMemberColumnName, string childMemberColumnName) =>
        childMemberColumnName;
}
