// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Honua.Architecture.Tests;

internal enum EvidenceKind
{
    Missing,

    ArchitectureTest,

    DotnetTest,

    ForeignTest,

    Workflow,

    SourceGenContract,

    GrpcProtoUrl,

    Source,

    Doc,

    Data,

    ExternalUrl,

    Other,
}

internal static class ProofEvidenceValidator
{
    public static IReadOnlyList<string> Validate(
        PublicInterfaceSurface surface,
        PublicInterfaceProof proof,
        string repoRoot)
    {
        var failures = new List<string>();
        var classified = proof.EvidenceLocations
            .Select(location => (Location: location, Kind: Classify(location, repoRoot)))
            .ToArray();

        // Existence is necessary (but not sufficient). Preserved from the original File.Exists check.
        foreach (var (location, kind) in classified)
        {
            if (kind == EvidenceKind.Missing)
            {
                failures.Add(
                    $"evidence location '{location}' for surface '{surface.SurfaceId}' " +
                    $"({proof.ProofClass}) must exist");
            }
        }

        // Planned / bounded-child proofs are honestly unfinished (a follow-up ticket is required
        // elsewhere); they are not asserting a live gate, so the gate requirement does not apply.
        if (!string.Equals(proof.Status, "implemented", StringComparison.OrdinalIgnoreCase))
        {
            return failures;
        }

        var laneTokens = SplitLane(proof.ExecutionLane);
        var automatedTokens = laneTokens.Where(IsAutomatedLaneToken).ToArray();

        if (automatedTokens.Length > 0)
        {
            if (!IsGateSatisfied(proof, classified, automatedTokens))
            {
                var citedKinds = string.Join(", ", classified.Select(entry => $"{entry.Location}={entry.Kind}"));
                failures.Add(
                    $"proof '{proof.ProofClass}' on surface '{surface.SurfaceId}' declares automated " +
                    $"execution lane '{proof.ExecutionLane}' but cites no executable gate that lane " +
                    $"runs — a document or model that merely exists is not proof (evidence: {citedKinds})");
            }
        }
        else
        {
            // Purely manual/review lane: admissible only as corroboration of a surface that is
            // gated for real elsewhere. Manual evidence can never be the sole substantiation.
            var hasGatedSibling = surface.Proofs.Any(sibling =>
                !ReferenceEquals(sibling, proof) &&
                string.Equals(sibling.Status, "implemented", StringComparison.OrdinalIgnoreCase) &&
                HasAutomatedGate(sibling, repoRoot));

            if (!hasGatedSibling)
            {
                failures.Add(
                    $"proof '{proof.ProofClass}' on surface '{surface.SurfaceId}' runs only on the " +
                    $"manual lane '{proof.ExecutionLane}' and the surface carries no automated-gate " +
                    "proof — manual/review evidence cannot be the sole substantiation of a surface");
            }
        }

        return failures;
    }

    private static bool HasAutomatedGate(PublicInterfaceProof proof, string repoRoot)
    {
        var automatedTokens = SplitLane(proof.ExecutionLane).Where(IsAutomatedLaneToken).ToArray();
        if (automatedTokens.Length == 0)
        {
            return false;
        }

        var classified = proof.EvidenceLocations
            .Select(location => (Location: location, Kind: Classify(location, repoRoot)))
            .ToArray();

        return IsGateSatisfied(proof, classified, automatedTokens);
    }

    private static bool IsGateSatisfied(
        PublicInterfaceProof proof,
        (string Location, EvidenceKind Kind)[] classified,
        string[] automatedTokens) =>
        automatedTokens.Any(token =>
            classified.Any(entry => IsGateCompatible(token, entry.Kind, proof.ProofClass, entry.Location)));

    private static bool IsGateCompatible(string laneToken, EvidenceKind kind, string proofClass, string location)
    {
        // Order matters: "ci:test-all+architecture" splits into "ci:test-all" and "architecture";
        // the "architecture" / "test-all" checks must win over the generic "ci:" fallback.
        if (laneToken.Contains("architecture", StringComparison.OrdinalIgnoreCase))
        {
            return kind == EvidenceKind.ArchitectureTest;
        }

        if (laneToken.Contains("test-all", StringComparison.OrdinalIgnoreCase))
        {
            // The test-all lane (ci.yml) runs the whole dotnet + python + js suite, so any of those
            // test kinds is a gate it executes. For contract-governance, a source-generated wire
            // contract additionally counts: the warnings-as-errors Release build gates its shape.
            return kind is EvidenceKind.DotnetTest or EvidenceKind.ArchitectureTest or EvidenceKind.ForeignTest
                || (kind == EvidenceKind.SourceGenContract
                    && string.Equals(proofClass, "contract-governance", StringComparison.OrdinalIgnoreCase));
        }

        if (laneToken.StartsWith("nightly:", StringComparison.OrdinalIgnoreCase))
        {
            return kind == EvidenceKind.Workflow
                && WorkflowMatchesLane(location, laneToken["nightly:".Length..]);
        }

        if (laneToken.StartsWith("repo:honua-io/geospatial-grpc", StringComparison.OrdinalIgnoreCase))
        {
            return kind == EvidenceKind.GrpcProtoUrl;
        }

        if (laneToken.StartsWith("ci:", StringComparison.OrdinalIgnoreCase))
        {
            // Broad CI lanes run the whole test + workflow suite; any executed test or workflow gate
            // is a valid gate for a ci: lane.
            return kind is EvidenceKind.Workflow
                or EvidenceKind.DotnetTest
                or EvidenceKind.ForeignTest
                or EvidenceKind.ArchitectureTest;
        }

        return false;
    }

    private static bool WorkflowMatchesLane(string workflowPath, string laneCore)
    {
        var stem = Path.GetFileNameWithoutExtension(workflowPath);
        return string.Equals(stem, laneCore, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAutomatedLaneToken(string token) =>
        token.Contains("architecture", StringComparison.OrdinalIgnoreCase)
        || token.Contains("test-all", StringComparison.OrdinalIgnoreCase)
        || token.StartsWith("ci:", StringComparison.OrdinalIgnoreCase)
        || token.StartsWith("nightly:", StringComparison.OrdinalIgnoreCase)
        || token.StartsWith("repo:", StringComparison.OrdinalIgnoreCase);

    private static string[] SplitLane(string executionLane) =>
        executionLane.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static EvidenceKind Classify(string evidenceLocation, string repoRoot)
    {
        if (Uri.TryCreate(evidenceLocation, UriKind.Absolute, out var uri)
            && (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
                && uri.AbsolutePath.StartsWith("/honua-io/geospatial-grpc", StringComparison.OrdinalIgnoreCase)
                    ? EvidenceKind.GrpcProtoUrl
                    : EvidenceKind.ExternalUrl;
        }

        var normalized = evidenceLocation.Replace('\\', '/');

        if (!File.Exists(ArchitectureTestHelpers.CombinePath(repoRoot, evidenceLocation)))
        {
            return EvidenceKind.Missing;
        }

        if (normalized.StartsWith("tests/dotnet/Honua.Architecture.Tests/", StringComparison.OrdinalIgnoreCase)
            && normalized.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            var absolutePath = ArchitectureTestHelpers.CombinePath(repoRoot, evidenceLocation);
            return normalized.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase) || HasTestAttribute(absolutePath)
                ? EvidenceKind.ArchitectureTest
                : EvidenceKind.Other;
        }

        if (normalized.StartsWith("tests/dotnet/", StringComparison.OrdinalIgnoreCase)
            && normalized.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase))
        {
            return EvidenceKind.DotnetTest;
        }

        if (IsForeignTest(normalized))
        {
            return EvidenceKind.ForeignTest;
        }

        if (normalized.StartsWith(".github/workflows/", StringComparison.OrdinalIgnoreCase)
            && (normalized.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)
                || normalized.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)))
        {
            return EvidenceKind.Workflow;
        }

        if (normalized.StartsWith("src/", StringComparison.OrdinalIgnoreCase)
            && normalized.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            return IsSourceGeneratedContract(ArchitectureTestHelpers.CombinePath(repoRoot, evidenceLocation))
                ? EvidenceKind.SourceGenContract
                : EvidenceKind.Source;
        }

        if (normalized.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            return EvidenceKind.Doc;
        }

        if (normalized.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return EvidenceKind.Data;
        }

        return EvidenceKind.Other;
    }

    private static bool IsForeignTest(string normalizedPath)
    {
        if (normalizedPath.StartsWith("tests/python/", StringComparison.OrdinalIgnoreCase)
            && normalizedPath.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(normalizedPath);
            return name.StartsWith("test_", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("_test.py", StringComparison.OrdinalIgnoreCase);
        }

        if ((normalizedPath.StartsWith("tests/js/", StringComparison.OrdinalIgnoreCase)
                || normalizedPath.StartsWith("tests/js-browser/", StringComparison.OrdinalIgnoreCase))
            && (normalizedPath.EndsWith(".test.ts", StringComparison.OrdinalIgnoreCase)
                || normalizedPath.EndsWith(".spec.ts", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static readonly HashSet<string> ArchitectureTestAttributeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Fact",
        "FactAttribute",
        "Theory",
        "TheoryAttribute",
        "ArchitectureTest",
        "ArchitectureTestAttribute",
    };

    private static bool HasTestAttribute(string absolutePath)
    {
        try
        {
            var syntaxRoot = ArchitectureTestHelpers.ParseSyntaxTree(File.ReadAllText(absolutePath));
            return syntaxRoot.DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .SelectMany(method => method.AttributeLists)
                .SelectMany(list => list.Attributes)
                .Any(attribute => ArchitectureTestAttributeNames.Contains(GetAttributeShortName(attribute.Name)));
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string GetAttributeShortName(NameSyntax name) => name switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax aliased => aliased.Name.Identifier.ValueText,
        _ => name.ToString(),
    };

    private static bool IsSourceGeneratedContract(string absolutePath)
    {
        try
        {
            var text = File.ReadAllText(absolutePath);
            return text.Contains("JsonSerializerContext", StringComparison.Ordinal)
                || text.Contains("[JsonSerializable", StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
