using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace M2DPlus.Core.Tests;

public sealed class ExceptionFilterSourceTests
{
    [Fact]
    public void ExceptionFiltersCannotUsePatternCombinators()
    {
        // A lock elsewhere in the protected try can share compiler temporaries with the filter.
        // Keep the source rule broader than the optimized-compiler trigger.
        var root = ReleaseIlTests.Repository;
        var failures = new List<string>();
        foreach (var folder in new[] { "src", "tools" })
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories)
                     .Order(StringComparer.Ordinal))
        {
            var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file);
            foreach (var filter in tree.GetRoot().DescendantNodes().OfType<CatchFilterClauseSyntax>())
            foreach (var pattern in filter.DescendantNodes().Where(n => n is BinaryPatternSyntax or UnaryPatternSyntax))
            {
                var line = tree.GetLineSpan(pattern.Span).StartLinePosition.Line + 1;
                failures.Add($"{Path.GetRelativePath(root, file)}:{line}: use typed catches or Boolean operators instead of '{pattern}'.");
            }
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }
}
