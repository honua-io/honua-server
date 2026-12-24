// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class ErrorHandlingPolicyTests
{
    private const string FeaturesRelativePath = "src/Honua.Server/Features";
    private const string ServerRelativePath = "src/Honua.Server";
    private const string GlobalMiddlewareRelativePath =
        "src/Honua.Hosting/Features/Middleware/GlobalExceptionMiddleware.cs";
    private const string ProgramRelativePath = "src/Honua.Server/Program.cs";

    private static readonly string[] ErrorHandlingMarkers =
    {
        "StandardErrorHelpers",
        "Wfs20ErrorResults",
        "ScimErrorResult",
        "TypedResults.Problem",
        "Results.Problem",
        "TypedResults.BadRequest",
        "Results.BadRequest",
        "TypedResults.NotFound",
        "Results.NotFound",
        "TypedResults.UnprocessableEntity",
        "Results.UnprocessableEntity",
        "ProblemDetails",
        "ProblemDetailsHelpers",
        "AdminResponseWriter",
        "ErrorResponse",
    };

    private static readonly HashSet<string> EndpointFilesWithoutInlineErrorHandling = new(StringComparer.Ordinal)
    {
        // Pure route-table partials and dispatcher files whose handlers live
        // in companion files that *do* carry error-handling scaffolding.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "AdminInfoEndpoints.cs"),
        // The reads and writes run through AdminLayerAuthoringEndpoints.DisplaySpatial, which shapes the
        // 400, 404, 409 and 422 problem details.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "AdminLayerAuthoringEndpoints.Extrusion.cs"),
        // Pure route wiring. Request validation and stream failure handling live in
        // AdminLiveStream (400 for an unknown topic, catch of cancellation and IO).
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "AdminLiveEndpoints.cs"),
        // Read-only configuration snapshot; returns current raster admission limits directly.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "AdminRasterLimitsEndpoints.cs"),
        // Pure route wiring. AssetProfileService shapes every error through AssetCommandHttp
        // (field-level validation problems, 403/404/409 admin problem details).
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Assets", "AssetProfileEndpoints.cs"),
        // Pure route wiring. WorkTaskService shapes every error through AssetCommandHttp.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Tasks", "WorkTaskEndpoints.cs"),
        // Pure route-table partial. WorkTaskAttachmentService shapes every error through AssetCommandHttp.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Tasks", "WorkTaskEndpoints.Attachments.cs"),
        // Cancellation helpers delegate error shaping to TryReconcileDurableCancelAsync
        // in the main partial; this file only bridges successful results.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "OperationsProgressEndpoints.CancellationResults.cs"),
        // Scene request and COPC file validation helpers return diagnostics to the
        // register and update handlers in SceneDatasetEndpoints, which shape HTTP errors.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "SceneDatasetEndpoints.Copc.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "SceneDatasetEndpoints.Requests.cs"),
        // Admission partition resolution only: no handler; the session-limit refusal is shaped in FeatureStreamEndpoints.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Streaming", "FeatureStreamEndpoints.Admission.cs"),
        // Projected bbox validation helper returning a tuple error to FeatureStreamEndpoints.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Streaming", "FeatureStreamEndpoints.BboxProjection.cs"),
        // Layer lookup only: no handler; the endpoints shape the error for a number that does not say which layer it means.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Streaming", "FeatureStreamEndpoints.LayerChoice.cs"),
        // Admission revalidation helpers only: a revoked stream ends through the authorization filter.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Streaming", "FeatureStreamEndpoints.LiveSecurity.cs"),
        // SAML single-logout relay page rendering only: no handler; SamlEndpoints validates the logout request and shapes its errors.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Identity", "Saml", "SamlEndpoints.RelayPage.cs"),
        // Authentication filter partial delegating refusal responses to TooManyAttemptsResponse and Unauthorized().
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Identity", "Scim", "ScimEndpoints.Authentication.cs"),
        // Pure route wiring. FormXlsFormService shapes every import and export failure
        // (400 query and workbook diagnostics, 404 unpublished package, 422 export diagnostics) as admin problem details.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Forms", "FormXlsFormEndpoints.cs"),
        // Error shaping uses the alert-admin surface's ApiResponse failure envelope
        // (Results.Json + 400), which the marker scan does not recognize; failures
        // beyond request validation are handled by the global exception middleware.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "AlertOpsAdminEndpoints.cs"),
        // Error shaping uses the admin ApiResponse failure envelope (TypedResults.Json
        // with 400/404/409/422), which the marker scan does not recognize; unexpected
        // failures are handled by the global exception middleware.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "Exports", "ExportAdminEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "FeatureOverviewEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "GeocodingAdminEndpoints.cs"),
        // Error shaping uses ApiResponse<T>.Failure via Results.Json with explicit 400 status code.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "GeoprocessingUsageEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "LicenseAdminEndpoints.cs"),
        // Read-only diagnostics endpoints returning telemetry/recent-error snapshots via Results.Json.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "ObservabilityEndpoints.cs"),
        // Error shaping uses a private JsonProblem helper returning Results.Json with status code and code/message.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "CloudDemo", "CloudDemoEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Collaboration", "CollaborationEndpoints.cs"),
        // Error shaping is a private Problem helper that returns Results.Json with a code and message.
        // The marker scan does not recognize that helper.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "ControlPlane", "ControlPlaneEventEndpoints.cs"),
        // Pure route-table wiring; all request validation + error shaping (StandardErrorHelpers
        // BadRequest/NotFound/NotImplemented) lives in the companion DataEnrichmentRequestHandlers.cs.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "DataEnrichment", "DataEnrichmentEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Forms", "FormPackageEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "FieldWorkflows", "Export", "FieldExportEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "FieldWorkflows", "Review", "FieldReviewEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Geocoding", "GeocodingEndpoints.cs"),
        // Read-only operational status rollup returning OperateStatusResponse via Results.Json.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Operations", "Status", "OperateStatusEndpoints.cs"),
        // Pure route wiring; request validation and error shaping live in SpatialAnalyticsRequestHandlers.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "SpatialAnalytics", "SpatialAnalyticsEndpoints.cs"),
        // Delegates layer-not-found and access errors to LayerValidationHelpers.ValidationProtocol.ProblemJson.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "Tiles", "TileJsonEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "StaticMap", "StaticMapEndpoints.cs"),
        // Pure DTO mapping partial for TemporalHistorySlicesEndpoints.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Temporal", "TemporalHistorySlicesEndpoints.Mapping.cs"),
    };

    private static readonly Regex IntentionalMarkerRegex = new(
        @"(?<!not\s+)\bintentional\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    [ArchitectureTest]
    public void GlobalExceptionMiddleware_IsWiredInProgram()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var middlewarePath = ArchitectureTestHelpers.CombinePath(repoRoot, GlobalMiddlewareRelativePath);
        var programPath = ArchitectureTestHelpers.CombinePath(repoRoot, ProgramRelativePath);

        File.Exists(middlewarePath).Should().BeTrue(
            "the audit relies on src/Honua.Hosting/.../GlobalExceptionMiddleware.cs being present "
            + "as the safety net for unhandled exceptions");
        File.Exists(programPath).Should().BeTrue(
            "Program.cs is expected to wire the global exception handler");

        var middlewareSource = File.ReadAllText(middlewarePath);
        middlewareSource.Should().Contain("class GlobalExceptionMiddleware",
            "the middleware class must keep its known name so the wiring test stays valid");

        var programSource = File.ReadAllText(programPath);
        programSource.Should().Contain("UseGlobalExceptionHandling()",
            "Program.cs must call app.UseGlobalExceptionHandling() so unhandled exceptions are "
            + "caught before they reach the wire");
    }

    [ArchitectureTest]
    public void EveryEndpointFile_HasErrorHandlingScaffolding()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var endpointFiles = EnumerateEndpointFiles(ArchitectureTestHelpers.CombinePath(repoRoot, FeaturesRelativePath));
        endpointFiles.Should().NotBeEmpty("the guard must scan endpoint files under " + FeaturesRelativePath);

        var missingFiles = EndpointFilesWithoutInlineErrorHandling
            .Where(relative => !File.Exists(ArchitectureTestHelpers.CombinePath(repoRoot, relative)))
            .OrderBy(relative => relative, StringComparer.Ordinal)
            .ToList();

        var (offenders, staleAllowlist) = PartitionEndpointScaffolding(repoRoot, endpointFiles);

        missingFiles.Should().BeEmpty(
            "allowlisted files in " + nameof(EndpointFilesWithoutInlineErrorHandling)
            + " must exist on disk; remove stale paths:\n  - " + string.Join("\n  - ", missingFiles));
        staleAllowlist.Should().BeEmpty(
            "allowlisted files that now contain inline error-handling scaffolding should be removed from "
            + nameof(EndpointFilesWithoutInlineErrorHandling) + ":\n  - " + string.Join("\n  - ", staleAllowlist));
        offenders.Should().BeEmpty(
            "every endpoint file under " + FeaturesRelativePath + " should include a try/catch statement, "
            + "use a project error-formatting helper, or be listed in "
            + nameof(EndpointFilesWithoutInlineErrorHandling) + ":\n  - " + string.Join("\n  - ", offenders));
    }

    private static string[] EnumerateEndpointFiles(string featuresRoot)
        => Directory.EnumerateFiles(featuresRoot, "*Endpoints.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(featuresRoot, "*Endpoints.*.cs", SearchOption.AllDirectories))
            .Where(path => !ArchitectureTestHelpers.IsBuildOutputPath(path))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

    private static (List<string> Offenders, List<string> StaleAllowlist) PartitionEndpointScaffolding(
        string repoRoot,
        string[] endpointFiles)
    {
        var offenders = new List<string>();
        var staleAllowlist = new List<string>();

        foreach (var file in endpointFiles)
        {
            var relative = Path.GetRelativePath(repoRoot, file);
            var hasScaffolding = HasInlineErrorHandling(ArchitectureTestHelpers.ParseSyntaxTree(File.ReadAllText(file)));

            if (EndpointFilesWithoutInlineErrorHandling.Contains(relative))
            {
                if (hasScaffolding)
                {
                    staleAllowlist.Add(relative);
                }

                continue;
            }

            if (!hasScaffolding)
            {
                offenders.Add(relative);
            }
        }

        return (offenders, staleAllowlist);
    }

    [ArchitectureTest]
    public void Server_AvoidsBareExceptionThrows()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var serverRoot = ArchitectureTestHelpers.CombinePath(repoRoot, ServerRelativePath);
        var (offenders, scannedFiles) = FindBareExceptionThrows(repoRoot, serverRoot);

        scannedFiles.Should().BeGreaterThan(0, "the guard must scan C# files under " + ServerRelativePath);

        offenders.Should().BeEmpty(
            "throw new Exception(...) is too generic for production code; use a specific "
            + "exception type (ArgumentException, InvalidOperationException, etc.) or one of the "
            + "domain-specific exceptions. If the call site is intentional, suffix it with a "
            + "trailing `// intentional` comment. Offenders:\n  - "
            + string.Join("\n  - ", offenders));
    }

    private static (List<string> Offenders, int ScannedFiles) FindBareExceptionThrows(string repoRoot, string serverRoot)
    {
        var offenders = new List<string>();
        var scannedFiles = 0;

        foreach (var file in Directory.EnumerateFiles(serverRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (IsGeneratedOrBinary(file))
            {
                continue;
            }

            scannedFiles++;
            var root = ArchitectureTestHelpers.ParseSyntaxTree(File.ReadAllText(file));
            foreach (var creation in root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
            {
                if (IsBareExceptionType(creation.Type)
                    && creation.Parent is (ThrowStatementSyntax or ThrowExpressionSyntax)
                    && !IsIntentionallyMarked(creation.Parent))
                {
                    offenders.Add($"{Path.GetRelativePath(repoRoot, file)}:{ArchitectureTestHelpers.GetLineNumber(creation)}");
                }
            }
        }

        return (offenders, scannedFiles);
    }

    [ArchitectureTest]
    public void Server_AvoidsEmptyExceptionCatches()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var serverRoot = ArchitectureTestHelpers.CombinePath(repoRoot, ServerRelativePath);
        var offenders = new List<string>();
        var scannedFiles = 0;

        foreach (var file in Directory.EnumerateFiles(serverRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (IsGeneratedOrBinary(file))
            {
                continue;
            }

            scannedFiles++;
            var root = ArchitectureTestHelpers.ParseSyntaxTree(File.ReadAllText(file));
            foreach (var catchClause in root.DescendantNodes().OfType<CatchClauseSyntax>())
            {
                if (catchClause.Declaration is not null && !IsBareExceptionType(catchClause.Declaration.Type))
                {
                    continue;
                }

                if (catchClause.Block.Statements.Count > 0)
                {
                    continue;
                }

                if (HasExplanatoryCommentInsideBlock(catchClause.Block) || IsIntentionallyMarked(catchClause))
                {
                    continue;
                }

                offenders.Add(
                    $"{Path.GetRelativePath(repoRoot, file)}:{ArchitectureTestHelpers.GetLineNumber(catchClause)}");
            }
        }

        scannedFiles.Should().BeGreaterThan(0, "the guard must scan C# files under " + ServerRelativePath);

        offenders.Should().BeEmpty(
            "empty `catch (Exception) { }` blocks hide failure modes. Log the exception, "
            + "rethrow a more specific one, or add a comment inside the catch block explaining "
            + "why silently swallowing is acceptable. Offenders:\n  - "
            + string.Join("\n  - ", offenders));
    }

    private static bool HasInlineErrorHandling(CompilationUnitSyntax root)
    {
        if (root.DescendantNodes().OfType<TryStatementSyntax>().Any())
        {
            return true;
        }

        foreach (var node in root.DescendantNodes())
        {
            if (node is MemberAccessExpressionSyntax member)
            {
                var qualified = member.Expression.ToString() + "." + member.Name.Identifier.ValueText;
                if (ErrorHandlingMarkers.Any(marker =>
                        string.Equals(qualified, marker, StringComparison.Ordinal) ||
                        qualified.EndsWith("." + marker, StringComparison.Ordinal)))
                {
                    return true;
                }
            }
            else if (node is IdentifierNameSyntax identifier)
            {
                if (ErrorHandlingMarkers.Contains(identifier.Identifier.ValueText, StringComparer.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsBareExceptionType(TypeSyntax typeSyntax)
    {
        var text = typeSyntax.ToString().Trim();
        return string.Equals(text, "Exception", StringComparison.Ordinal)
            || string.Equals(text, "System.Exception", StringComparison.Ordinal)
            || string.Equals(text, "global::System.Exception", StringComparison.Ordinal);
    }

    private static bool HasExplanatoryCommentInsideBlock(BlockSyntax block)
    {
        var triviaList = block.OpenBraceToken.TrailingTrivia
            .Concat(block.CloseBraceToken.LeadingTrivia);

        foreach (var trivia in triviaList)
        {
            if (trivia.Kind() is not (SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia))
            {
                continue;
            }

            var content = trivia.ToString()
                .TrimStart('/', '*', ' ', '\t', '\r', '\n')
                .TrimEnd('/', '*', ' ', '\t', '\r', '\n');
            if (!string.IsNullOrWhiteSpace(content))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsIntentionallyMarked(SyntaxNode node)
    {
        foreach (var trivia in node.GetLeadingTrivia().Concat(node.GetTrailingTrivia()))
        {
            if (trivia.Kind() is not (SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia))
            {
                continue;
            }

            if (IntentionalMarkerRegex.IsMatch(trivia.ToString()))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsGeneratedOrBinary(string filePath)
    {
        if (ArchitectureTestHelpers.IsBuildOutputPath(filePath))
        {
            return true;
        }

        return filePath.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(".AssemblyInfo.cs", StringComparison.OrdinalIgnoreCase);
    }
}
