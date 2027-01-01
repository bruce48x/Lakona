using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Lakona.Testing.Compilation;

internal static class ValueTaskUsage
{
    public static IEnumerable<string> Violations(SyntaxTree tree)
    {
        foreach (var member in tree.GetRoot().DescendantNodes().OfType<MemberAccessExpressionSyntax>())
        {
            if (member.Name.Identifier.ValueText is not ("CompletedTask" or "FromResult") ||
                member.Expression.GetLastToken().ValueText != "ValueTask") continue;
            var line = member.GetLocation().GetLineSpan();
            yield return $"{line.Path}:{line.StartLinePosition.Line + 1} {member}";
        }
    }
}
