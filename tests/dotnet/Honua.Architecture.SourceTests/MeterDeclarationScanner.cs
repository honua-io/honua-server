// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Honua.Architecture.Tests;

internal sealed record ParsedSourceFile(string RelativePath, SyntaxTree Tree);

internal sealed record MeterScanResult(
    IReadOnlyList<(string Location, string MeterName)> Declared,
    IReadOnlyList<string> Unresolved);

internal sealed class MeterDeclarationScanner
{
    private readonly MeterConstantResolver _constants;

    private MeterDeclarationScanner(MeterConstantResolver constants)
    {
        _constants = constants;
    }

    public static MeterDeclarationScanner Create(IReadOnlyList<ParsedSourceFile> files)
        => new(MeterConstantResolver.Create(files));

    public HashSet<string> ParseExportedMeterNames(ParsedSourceFile extensionsFile)
    {
        var root = extensionsFile.Tree.GetCompilationUnitRoot();
        var field = root.DescendantNodes()
            .OfType<VariableDeclaratorSyntax>()
            .Single(v => string.Equals(v.Identifier.ValueText, "_meterNames", StringComparison.Ordinal));

        var initializer = field.Initializer?.Value;
        initializer.Should().NotBeNull("_meterNames in src/Honua.ServiceDefaults/Extensions.cs must have an initializer");

        var elements = ExtractCollectionElements(initializer!);
        elements.Should().NotBeEmpty("_meterNames must list at least one meter name");

        var exported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in elements)
        {
            var meterName = _constants.Resolve(element, field);
            meterName.Should().NotBeNull(
                "every entry in _meterNames must resolve to a constant string, but '{0}' did not",
                element);
            exported.Add(meterName!);
        }

        return exported;
    }

    public MeterScanResult Scan(IReadOnlyList<ParsedSourceFile> files)
    {
        var results = new MeterScanAccumulator();

        foreach (var file in files)
        {
            new FileMeterScanner(_constants, file, results).Scan();
        }

        return results.ToResult();
    }

    private static ExpressionSyntax[] ExtractCollectionElements(ExpressionSyntax expression)
        => expression switch
        {
            CollectionExpressionSyntax collection => collection.Elements
                .OfType<ExpressionElementSyntax>()
                .Select(element => element.Expression)
                .ToArray(),
            ArrayCreationExpressionSyntax { Initializer: { } init } => init.Expressions.ToArray(),
            ImplicitArrayCreationExpressionSyntax { Initializer: { } init } => init.Expressions.ToArray(),
            InitializerExpressionSyntax init => init.Expressions.ToArray(),
            _ => []
        };

    private sealed class MeterScanAccumulator
    {
        public List<(string Location, string MeterName)> Declared { get; } = [];

        public List<string> Unresolved { get; } = [];

        public MeterScanResult ToResult() => new(Declared, Unresolved);
    }

    private sealed class FileMeterScanner
    {
        private readonly MeterConstantResolver _constants;
        private readonly ParsedSourceFile _file;
        private readonly MeterScanAccumulator _results;
        private readonly CompilationUnitSyntax _root;
        private readonly bool _importsMetrics;

        public FileMeterScanner(MeterConstantResolver constants, ParsedSourceFile file, MeterScanAccumulator results)
        {
            _constants = constants;
            _file = file;
            _results = results;
            _root = file.Tree.GetCompilationUnitRoot();
            _importsMetrics = _root.Usings.Any(u =>
                string.Equals(u.Name?.ToString(), "System.Diagnostics.Metrics", StringComparison.Ordinal));
        }

        public void Scan()
        {
            ScanExplicitCreations();
            ScanImplicitCreations();
            ScanFactoryCreations();
        }

        private void ScanExplicitCreations()
        {
            foreach (var creation in _root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
            {
                if (IsMeterType(creation.Type))
                {
                    RecordCreation(creation, creation.ArgumentList);
                }
            }
        }

        private void ScanImplicitCreations()
        {
            foreach (var creation in _root.DescendantNodes().OfType<ImplicitObjectCreationExpressionSyntax>())
            {
                if (IsImplicitMeterCreation(creation))
                {
                    RecordCreation(creation, creation.ArgumentList);
                }
            }
        }

        private void ScanFactoryCreations()
        {
            foreach (var invocation in _root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (invocation.Expression is MemberAccessExpressionSyntax memberAccess
                    && string.Equals(memberAccess.Name.Identifier.ValueText, "Create", StringComparison.Ordinal)
                    && IsMeterFactoryReceiver(memberAccess.Expression, invocation))
                {
                    RecordCreation(invocation, invocation.ArgumentList);
                }
            }
        }

        private void RecordCreation(SyntaxNode node, ArgumentListSyntax? argumentList)
        {
            var line = _file.Tree.GetLineSpan(node.Span).StartLinePosition.Line + 1;
            var location = $"{_file.RelativePath}:{line}";

            var nameExpression = ExtractMeterNameExpression(argumentList);
            var meterName = nameExpression is null ? null : _constants.Resolve(nameExpression, node);
            if (meterName is not null)
            {
                _results.Declared.Add((location, meterName));
                return;
            }

            _results.Unresolved.Add($"{location}: {node}");
        }

        private static ExpressionSyntax? ExtractMeterNameExpression(ArgumentListSyntax? argumentList)
        {
            if (argumentList is null || argumentList.Arguments.Count == 0)
            {
                return null;
            }

            var named = argumentList.Arguments.FirstOrDefault(arg =>
                string.Equals(arg.NameColon?.Name.Identifier.ValueText, "name", StringComparison.Ordinal));
            var first = (named ?? argumentList.Arguments[0]).Expression;

            if (first is ObjectCreationExpressionSyntax optionsCreation
                && MeterConstantResolver.IsSimpleTypeName(optionsCreation.Type, "MeterOptions"))
            {
                return ExtractMeterNameExpression(optionsCreation.ArgumentList);
            }

            return first;
        }

        private bool IsImplicitMeterCreation(ImplicitObjectCreationExpressionSyntax creation)
        {
            if (creation.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } })
            {
                return IsMeterType(declaration.Type);
            }

            if (creation.Parent is ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax property })
            {
                return IsMeterType(property.Type);
            }

            return creation.Parent is AssignmentExpressionSyntax { Left: IdentifierNameSyntax id }
                && IsDeclaredWithType(id.Identifier.ValueText, creation, IsMeterType);
        }

        private bool IsMeterType(TypeSyntax type)
            => string.Equals(type.ToString(), "System.Diagnostics.Metrics.Meter", StringComparison.Ordinal)
                || (_importsMetrics && MeterConstantResolver.IsSimpleTypeName(type, "Meter"));

        private static bool IsMeterFactoryReceiver(ExpressionSyntax receiver, SyntaxNode context)
        {
            var name = receiver switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: IdentifierNameSyntax id } => id.Identifier.ValueText,
                _ => null
            };

            return name is not null
                && IsDeclaredWithType(name, context, static type => MeterConstantResolver.IsSimpleTypeName(type, "IMeterFactory"));
        }

        private static bool IsDeclaredWithType(string identifier, SyntaxNode context, Func<TypeSyntax, bool> predicate)
        {
            foreach (var ancestor in context.Ancestors())
            {
                if (ancestor is BaseMethodDeclarationSyntax method && IsDeclaredInMethod(identifier, method, predicate))
                {
                    return true;
                }

                if (ancestor is TypeDeclarationSyntax typeDecl && IsDeclaredInType(identifier, typeDecl, predicate))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsDeclaredInMethod(
            string identifier,
            BaseMethodDeclarationSyntax method,
            Func<TypeSyntax, bool> predicate)
        {
            if (method.ParameterList.Parameters.Any(p =>
                string.Equals(p.Identifier.ValueText, identifier, StringComparison.Ordinal)
                && p.Type is not null
                && predicate(p.Type)))
            {
                return true;
            }

            return method.Body is not null
                && method.Body.DescendantNodes()
                    .OfType<VariableDeclarationSyntax>()
                    .Any(decl => predicate(decl.Type)
                        && decl.Variables.Any(v => string.Equals(v.Identifier.ValueText, identifier, StringComparison.Ordinal)));
        }

        private static bool IsDeclaredInType(
            string identifier,
            TypeDeclarationSyntax typeDecl,
            Func<TypeSyntax, bool> predicate)
        {
            if (typeDecl.ParameterList is { } primaryParameters
                && primaryParameters.Parameters.Any(p =>
                    string.Equals(p.Identifier.ValueText, identifier, StringComparison.Ordinal)
                    && p.Type is not null
                    && predicate(p.Type)))
            {
                return true;
            }

            if (typeDecl.Members.OfType<FieldDeclarationSyntax>().Any(field =>
                predicate(field.Declaration.Type)
                && field.Declaration.Variables.Any(v => string.Equals(v.Identifier.ValueText, identifier, StringComparison.Ordinal))))
            {
                return true;
            }

            return typeDecl.Members.OfType<PropertyDeclarationSyntax>().Any(prop =>
                string.Equals(prop.Identifier.ValueText, identifier, StringComparison.Ordinal)
                && predicate(prop.Type));
        }
    }
}
