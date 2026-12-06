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
    public void ProductionTranscriptSigning_DelegatesToManagedKeyWithoutImportingPrivateKeys()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var sourceRoot = ArchitectureTestHelpers.CombinePath(root, "src", "Honua.Ai");
        var signerSource = File.ReadAllText(ArchitectureTestHelpers.CombinePath(
            sourceRoot, "Features", "StudioAiProxy", "StudioAiTranscriptSigner.cs"));
        signerSource.Should().Contain("IManagedMlDsaSigningKey? signingKeyProvider");
        signerSource.Should().Contain("signingKeyProvider.SignAsync(");

        var sourceFiles = Directory
            .EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .ToArray();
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
            "the production transcript signer must never import ML-DSA private keys");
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

    [Fact]
    public void ProductionSigner_DoesNotGenerateFallbackKeyMaterial()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var signerPath = ArchitectureTestHelpers.CombinePath(
            root,
            "src",
            "Honua.Ai",
            "Features",
            "StudioAiProxy",
            "StudioAiTranscriptSigner.cs");
        var signerSource = File.ReadAllText(signerPath);

        signerSource.Should().NotContain("RandomNumberGenerator");
        signerSource.Should().NotContain("SecureRandom");
        signerSource.Should().NotContain("GenerateSeed");
        signerSource.Should().Contain("return null;",
            "missing or invalid managed signing configuration must fail closed");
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
