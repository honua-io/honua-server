// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Honua.Architecture.Tests;

internal static partial class ArchitectureTestHelpers
{
    private static readonly CSharpParseOptions SourceParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);

    internal static string ResolveRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(CombinePath(directory.FullName, "Honua.sln")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new FileNotFoundException("Unable to locate repository root.");
        }

        return directory.FullName;
    }

    internal static string CombinePath(params string[] segments)
    {
        for (var i = 1; i < segments.Length; i++)
        {
            if (Path.IsPathRooted(segments[i]))
            {
                throw new ArgumentException(
                    $"Path segment '{segments[i]}' at index {i} must be relative; Path.Combine would otherwise silently discard the preceding segments.",
                    nameof(segments));
            }
        }

        return Path.Join(segments);
    }

    internal static IReadOnlyList<string> DirectProjectReferenceNames(string csprojPath)
        => DirectReferenceValues(csprojPath, "ProjectReference")
            .Select(value => Path.GetFileNameWithoutExtension(value.Replace('\\', '/'))!)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();

    internal static IReadOnlyList<string> DirectPackageReferenceNames(string csprojPath)
        => DirectReferenceValues(csprojPath, "PackageReference").ToList();

    private static IEnumerable<string> DirectReferenceValues(string csprojPath, string elementName)
        => XDocument.Load(csprojPath)
            .Descendants(elementName)
            .Select(element => element.Attribute("Include")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!);

    internal static CompilationUnitSyntax ParseSyntaxTree(string source)
        => CSharpSyntaxTree.ParseText(source, SourceParseOptions).GetCompilationUnitRoot();

    internal static string StripComments(string source)
    {
        if (string.IsNullOrEmpty(source))
        {
            return source;
        }

        var root = CSharpSyntaxTree.ParseText(source, SourceParseOptions).GetRoot();
        char[]? buffer = null;

        foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: false))
        {
            if (trivia.Kind() is not (
                SyntaxKind.SingleLineCommentTrivia or
                SyntaxKind.MultiLineCommentTrivia or
                SyntaxKind.SingleLineDocumentationCommentTrivia or
                SyntaxKind.MultiLineDocumentationCommentTrivia))
            {
                continue;
            }

            buffer ??= source.ToCharArray();
            var span = trivia.Span;
            for (var i = span.Start; i < span.End && i < buffer.Length; i++)
            {
                if (buffer[i] is not ('\r' or '\n'))
                {
                    buffer[i] = ' ';
                }
            }
        }

        return buffer is null ? source : new string(buffer);
    }

    internal static int GetLineNumber(SyntaxNode node)
        => node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    internal static bool IsBuildOutputPath(string path)
    {
        var segments = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Contains("bin", StringComparer.OrdinalIgnoreCase)
            || segments.Contains("obj", StringComparer.OrdinalIgnoreCase);
    }

    internal static string? GetReceiverIdentifier(InvocationExpressionSyntax invocation)
        => invocation.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax receiver }
            ? receiver.Identifier.ValueText
            : null;

    internal static string? GetInvokedMethodName(InvocationExpressionSyntax invocation)
        => invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            IdentifierNameSyntax id => id.Identifier.ValueText,
            GenericNameSyntax generic => generic.Identifier.ValueText,
            _ => null,
        };

    internal static IReadOnlyList<InvocationExpressionSyntax> GetFluentChainInvocations(InvocationExpressionSyntax invocation)
    {
        var chain = new List<InvocationExpressionSyntax> { invocation };
        SyntaxNode current = invocation;
        while (current.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax next } member
               && ReferenceEquals(member.Expression, current))
        {
            chain.Add(next);
            current = next;
        }

        return chain;
    }

    internal static SyntaxNode GetEnclosingStatementOrRoot(InvocationExpressionSyntax invocation)
    {
        var top = GetFluentChainInvocations(invocation)[^1];
        return top.FirstAncestorOrSelf<StatementSyntax>() as SyntaxNode ?? top;
    }

    internal static string? GetAssignedVariableName(InvocationExpressionSyntax invocation)
    {
        var top = GetFluentChainInvocations(invocation)[^1];
        return top.Parent switch
        {
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator }
                => declarator.Identifier.ValueText,
            AssignmentExpressionSyntax { Left: IdentifierNameSyntax left } assignment
                when ReferenceEquals(assignment.Right, top)
                => left.Identifier.ValueText,
            _ => null,
        };
    }

    internal static IEnumerable<StatementSyntax> GetSubsequentStatementsInBlock(InvocationExpressionSyntax invocation)
    {
        var top = GetFluentChainInvocations(invocation)[^1];
        if (top.FirstAncestorOrSelf<StatementSyntax>() is not { Parent: BlockSyntax block } statement)
        {
            return [];
        }

        var index = block.Statements.IndexOf(statement);
        return index < 0 ? [] : block.Statements.Skip(index + 1);
    }

    internal static Dictionary<string, bool> CollectGroupDecisionFlagsInScope(
        SyntaxNode scope,
        int beforePosition,
        Func<IReadOnlyList<InvocationExpressionSyntax>, bool> hasDecision)
    {
        var statements = new List<(int Position, string VarName, string? ParentName, bool DirectFlag)>();

        foreach (var call in scope.DescendantNodes(descendIntoChildren: node =>
                     ReferenceEquals(node, scope) || node is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
                 .OfType<InvocationExpressionSyntax>())
        {
            if (call.SpanStart >= beforePosition || !string.Equals(GetInvokedMethodName(call), "MapGroup", StringComparison.Ordinal))
            {
                continue;
            }

            if (GetAssignedVariableName(call) is not { } assigned)
            {
                continue;
            }

            statements.Add((call.SpanStart, assigned, GetReceiverIdentifier(call), hasDecision(GetFluentChainInvocations(call))));
        }

        return ResolveGroupDecisionFlags(statements);
    }

    private static Dictionary<string, bool> ResolveGroupDecisionFlags(
        IEnumerable<(int Position, string VarName, string? ParentName, bool DirectFlag)> statements)
    {
        var flags = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var entry in statements.OrderBy(s => s.Position))
        {
            var inherited = entry.ParentName is not null
                && flags.TryGetValue(entry.ParentName, out var parentFlag)
                && parentFlag;
            flags[entry.VarName] = entry.DirectFlag || inherited;
        }

        return flags;
    }

    internal static SyntaxNode GetEnclosingCallableScope(SyntaxNode node)
    {
        foreach (var ancestor in node.Ancestors())
        {
            if (ancestor is MethodDeclarationSyntax
                or LocalFunctionStatementSyntax
                or ConstructorDeclarationSyntax
                or AnonymousFunctionExpressionSyntax)
            {
                return ancestor;
            }
        }

        return node.SyntaxTree.GetRoot();
    }

    internal static string NormalizeWhitespace(string text)
        => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
