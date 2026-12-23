// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Org.BouncyCastle.Crypto.Parameters;
using Xunit;

namespace Honua.Architecture.Tests;

public sealed class TranscriptProvenanceSigningBoundaryTests
{
    [Fact]
    public void ProductionAiAssembly_NeverImportsOrConstructsMlDsaPrivateKeys()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var sourceRoot = ArchitectureTestHelpers.CombinePath(root, "src", "Honua.Ai");
        Directory.Exists(ArchitectureTestHelpers.CombinePath(sourceRoot, "Features", "StudioAiProxy"))
            .Should().BeFalse("StudioAiProxy is retired per ADR-0081");

        var sourceFiles = Directory
            .EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .ToArray();
        sourceFiles.Should().NotBeEmpty("Honua.Ai source tree must contain C# files to scan");
        var syntaxTrees = sourceFiles
            .Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path))
            .ToArray();
        var compilation = CSharpCompilation.Create(
            "TranscriptProvenanceSigningBoundary",
            syntaxTrees,
            [
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(MLDsaPrivateKeyParameters).Assembly.Location),
            ]);

        var privateKeyConstructionFiles = syntaxTrees
            .Where(tree => ContainsPrivateKeyConstruction(compilation.GetSemanticModel(tree), tree))
            .Select(tree => tree.FilePath)
            .Select(Path.GetFullPath)
            .ToArray();

        privateKeyConstructionFiles.Should().BeEmpty(
            "Honua.Ai must never import or construct ML-DSA private keys");
    }

    [Theory]
    [InlineData("var key = MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_65, seed);")]
    [InlineData("var key = Org.BouncyCastle.Crypto.Parameters.MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_65, seed);")]
    public void PrivateKeyConstructionDetection_IsIndependentOfSourceSpelling(string construction)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(
            $$"""
            using Org.BouncyCastle.Crypto.Parameters;
            internal sealed class Example
            {
                private static void Create(byte[] seed)
                {
                    {{construction}}
                }
            }
            """);
        var compilation = CSharpCompilation.Create(
            "PrivateKeyConstructionDetection",
            [syntaxTree],
            [
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(MLDsaPrivateKeyParameters).Assembly.Location),
            ]);

        ContainsPrivateKeyConstruction(compilation.GetSemanticModel(syntaxTree), syntaxTree).Should().BeTrue();
    }

    private static bool ContainsPrivateKeyConstruction(SemanticModel semanticModel, SyntaxTree syntaxTree) =>
        syntaxTree.GetRoot()
            .DescendantNodes()
            .OfType<ExpressionSyntax>()
            .Where(node => node is BaseObjectCreationExpressionSyntax or InvocationExpressionSyntax)
            .Select(node => semanticModel.GetSymbolInfo(node).Symbol as IMethodSymbol)
            .Any(method => method?.ContainingType.ToDisplayString() ==
                "Org.BouncyCastle.Crypto.Parameters.MLDsaPrivateKeyParameters");
}
