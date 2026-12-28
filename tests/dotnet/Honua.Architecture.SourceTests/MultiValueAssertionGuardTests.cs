// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Honua.Architecture.Tests;

// Guards against passing multiple expected string values as separate arguments to
// FluentAssertions single-value assertion methods, where extra arguments silently
// become the `because` message and `becauseArgs` instead of being asserted.
public sealed class MultiValueAssertionGuardTests
{
    private static readonly HashSet<string> GuardedMethods = new(StringComparer.Ordinal)
    {
        "Contain",
        "NotContain",
        "ContainEquivalentOf",
        "NotContainEquivalentOf",
    };

    private static readonly CSharpParseOptions ParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    [Fact]
    public void Tests_DoNotPassMultipleExpectedValuesToSingleValueAssertion()
    {
        var testsRoot = ArchitectureTestHelpers.CombinePath(ArchitectureTestHelpers.ResolveRepositoryRoot(), "tests", "dotnet");
        var violations = new List<string>();
        foreach (var path in Directory.EnumerateFiles(testsRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (IsBuildOutput(path))
            {
                continue;
            }

            var relative = Path.GetRelativePath(testsRoot, path).Replace('\\', '/');
            violations.AddRange(FindViolations(relative, File.ReadAllText(path)));
        }

        violations.Should().BeEmpty(
            "pass multiple expected values as a collection (for example `.Contain([\"a\", \"b\"])`) " +
            "instead of separate arguments that FluentAssertions treats as `because` / `becauseArgs`");
    }

    [Fact]
    public void FindViolations_CatchesMultiValueCallsAndAllowsDictionaryOrBecause()
    {
        const string sample = """
            class Sample
            {
                void Cases()
                {
                    items.Should().Contain("a", "b", "c");
                    items.Should().NotContain("a", "b");
                    items.Select(x => x.Name).Should().Contain("a", "b");
                    items.Should().Contain(["a", "b", "c"]);
                    items.Should().NotContain(["a", "b"]);
                    dict.Should().Contain("key", "value");
                    dict.Should().Contain("color", "red", "validators judge the row");
                    text.Should().Contain("active-status=200", "{0}", run.Transcript);
                    items.Should().Contain("a", because: "explanation");
                }
            }
            """;

        var violations = FindViolations("Sample.cs", sample);
        violations.Should().HaveCount(3);
        violations[0].Should().Contain("Contain").And.Contain(":5:");
        violations[1].Should().Contain("NotContain").And.Contain(":6:");
        violations[2].Should().Contain("Contain").And.Contain(":7:");
    }

    internal static IReadOnlyList<string> FindViolations(string label, string source)
    {
        var root = CSharpSyntaxTree.ParseText(source, ParseOptions, path: label).GetRoot();
        var violations = new List<string>();
        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax access)
            {
                continue;
            }

            var methodName = access.Name.Identifier.Text;
            if (!GuardedMethods.Contains(methodName) || !IsFluentShouldChain(access.Expression))
            {
                continue;
            }

            var args = invocation.ArgumentList.Arguments;
            if (IsMultiValueCall(methodName, access.Expression, args))
            {
                var line = invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                violations.Add($"{label}:{line}: `.{methodName}(...)` passes {args.Count} string arguments");
            }
        }

        return violations;
    }

    private static bool IsMultiValueCall(
        string methodName,
        ExpressionSyntax receiver,
        SeparatedSyntaxList<ArgumentSyntax> args)
    {
        if (args.Count < 2 || args.Any(static arg => arg.NameColon is not null))
        {
            return false;
        }

        if (!IsPlainTokenLiteral(args[0].Expression) || !IsPlainTokenLiteral(args[1].Expression))
        {
            return false;
        }

        if (args.Count >= 3 && IsPlainTokenLiteral(args[2].Expression))
        {
            return true;
        }

        return methodName != "Contain" || ContainsSelectCall(receiver);
    }

    private static bool IsPlainTokenLiteral(ExpressionSyntax expression)
        => expression is LiteralExpressionSyntax literal
            && literal.IsKind(SyntaxKind.StringLiteralExpression)
            && literal.Token.ValueText is { Length: > 0 } value
            && !value.Any(char.IsWhiteSpace)
            && !value.Contains('{', StringComparison.Ordinal);

    private static bool IsFluentShouldChain(ExpressionSyntax receiver)
        => receiver.ToString().Contains(".Should()", StringComparison.Ordinal);

    private static bool ContainsSelectCall(ExpressionSyntax receiver)
        => receiver.ToString().Contains(".Select(", StringComparison.Ordinal);

    private static bool IsBuildOutput(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.Contains("/bin/", StringComparison.Ordinal)
            || normalized.Contains("/obj/", StringComparison.Ordinal);
    }
}
