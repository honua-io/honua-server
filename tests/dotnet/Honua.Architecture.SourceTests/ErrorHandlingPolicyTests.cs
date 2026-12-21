// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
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
        "try",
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
        "AdminResponseWriter",
        "ErrorResponse",
    };

    private static readonly HashSet<string> EndpointFilesWithoutInlineErrorHandling = new(System.StringComparer.Ordinal)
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
        // Admission revalidation helpers only: a revoked stream ends through the authorization filter.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Streaming", "FeatureStreamEndpoints.LiveSecurity.cs"),
        // SAML single-logout relay page rendering only: no handler; SamlEndpoints validates the logout request and shapes its errors.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Identity", "Saml", "SamlEndpoints.RelayPage.cs"),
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
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Admin", "LicenseAdminEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Collaboration", "CollaborationEndpoints.cs"),
        // Error shaping is a private Problem helper that returns Results.Json with a code and message.
        // The marker scan does not recognize that helper.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "ControlPlane", "ControlPlaneEventEndpoints.cs"),
        // Pure route-table wiring; all request validation + error shaping (StandardErrorHelpers
        // BadRequest/NotFound/NotImplemented) lives in the companion DataEnrichmentRequestHandlers.cs.
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "DataEnrichment", "DataEnrichmentEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "FileStorage", "FileStorageEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Forms", "FormPackageEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "FieldWorkflows", "Export", "FieldExportEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "FieldWorkflows", "Review", "FieldReviewEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Geocoding", "GeocodingEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Infrastructure", "Caching", "CachingEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "GeoServices", "FeatureServer", "FeatureServerEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "GeoServices", "MapServer", "MapServerEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "GeoServices", "NAServer", "NAServerEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "OData", "ODataEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "Ogc", "Api", "Coverages", "OgcCoveragesEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "Ogc", "Api", "Features", "FeaturesEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "Ogc", "Api", "Features", "OgcFeaturesEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "Ogc", "Api", "Processes", "CoreEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "Ogc", "Api", "Processes", "OgcProcessesEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "Ogc", "Api", "Tiles", "CoreEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "Ogc", "Api", "Tiles", "OgcTilesEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "Ogc", "Classic", "OgcClassicEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "Ogc", "Classic", "Wcs20", "Wcs20Endpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "Ogc", "Classic", "Wfs20", "Wfs20Endpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "Protocols", "Stac", "StacEndpoints.cs"),
        ArchitectureTestHelpers.CombinePath("src", "Honua.Server", "Features", "StaticMap", "StaticMapEndpoints.cs"),
    };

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
        var featuresRoot = ArchitectureTestHelpers.CombinePath(repoRoot, FeaturesRelativePath);

        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(featuresRoot, "*Endpoints.cs", SearchOption.AllDirectories)
                     .Concat(Directory.EnumerateFiles(featuresRoot, "*Endpoints.*.cs", SearchOption.AllDirectories)))
        {
            var relative = Path.GetRelativePath(repoRoot, file);
            if (EndpointFilesWithoutInlineErrorHandling.Contains(relative))
            {
                continue;
            }

            var source = StripComments(File.ReadAllText(file));
            if (ErrorHandlingMarkers.Any(marker => source.Contains(marker, System.StringComparison.Ordinal)))
            {
                continue;
            }

            offenders.Add(relative);
        }

        offenders.Sort(System.StringComparer.Ordinal);
        offenders.Should().BeEmpty(
            "every endpoint file under " + FeaturesRelativePath + " should either include a "
            + "try/catch, use the project's error-formatting helpers (StandardErrorHelpers, "
            + "Wfs20ErrorResults, ProblemDetails, etc.) or be added to "
            + nameof(EndpointFilesWithoutInlineErrorHandling) + " with a justification. The "
            + "GlobalExceptionMiddleware is the safety net but per-endpoint shaping is what "
            + "produces the customer-facing error contract. Offending files:\n  - "
            + string.Join("\n  - ", offenders));
    }

    [ArchitectureTest]
    public void Server_AvoidsBareExceptionThrows()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var serverRoot = ArchitectureTestHelpers.CombinePath(repoRoot, ServerRelativePath);

        // `throw new Exception("...");` is too generic for production code —
        // it loses the failure mode and forces callers to catch everything.
        var pattern = new Regex(@"throw\s+new\s+Exception\s*\(", RegexOptions.CultureInvariant);
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(serverRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (IsGeneratedOrBinary(file))
            {
                continue;
            }

            var source = StripComments(File.ReadAllText(file));
            foreach (Match match in pattern.Matches(source))
            {
                if (IsIntentionallyMarked(source, match.Index))
                {
                    continue;
                }
                offenders.Add($"{Path.GetRelativePath(repoRoot, file)}");
                break;
            }
        }

        offenders.Should().BeEmpty(
            "throw new Exception(...) is too generic for production code; use a specific "
            + "exception type (ArgumentException, InvalidOperationException, etc.) or one of the "
            + "domain-specific exceptions. If the call site is intentional, suffix it with a "
            + "trailing `// intentional` comment.");
    }

    [ArchitectureTest]
    public void Server_AvoidsEmptyExceptionCatches()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var serverRoot = ArchitectureTestHelpers.CombinePath(repoRoot, ServerRelativePath);

        // A pattern like `catch (Exception) { }` (optionally with `ex`) and a
        // body that holds nothing but whitespace is a smell — it silently
        // swallows every failure mode. A genuinely bare `catch { }` (no
        // exception type in parens at all — valid C#, and functionally
        // identical to `catch (Exception) { }`) is just as silent but does not
        // match the typed-catch alternative, so it is matched as a second
        // alternative below.
        var pattern = new Regex(
            @"catch\s*\(\s*Exception(?:\s+\w+)?\s*\)\s*(?:when\s*\([^)]*\)\s*)?\{\s*\}|catch\s*\{\s*\}",
            RegexOptions.CultureInvariant);
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(serverRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (IsGeneratedOrBinary(file))
            {
                continue;
            }

            var source = StripComments(File.ReadAllText(file));
            foreach (Match match in pattern.Matches(source))
            {
                if (IsIntentionallyMarked(source, match.Index))
                {
                    continue;
                }
                offenders.Add(Path.GetRelativePath(repoRoot, file));
                break;
            }
        }

        offenders.Should().BeEmpty(
            "empty `catch (Exception) { }` blocks hide failure modes. Log the exception, "
            + "rethrow a more specific one, or add a trailing `// intentional` comment "
            + "explaining why silently swallowing is acceptable.");
    }

    private static bool IsIntentionallyMarked(string source, int index)
    {
        // Look in the ~80 characters that follow for an `// intentional`
        // marker. Comments were stripped, so this scans the raw source after
        // the stripped one — defensive against the strip step having removed
        // the marker. We re-read the file's neighbourhood from the stripped
        // copy that callers pass us; if the comment was stripped, the marker
        // won't exist, so this conservatively returns false (the offender
        // counts).
        var window = source.Substring(index, System.Math.Min(120, source.Length - index));
        return window.Contains("intentional", System.StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGeneratedOrBinary(string filePath)
    {
        if (filePath.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", System.StringComparison.Ordinal)
            || filePath.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", System.StringComparison.Ordinal))
        {
            return true;
        }

        // Generated files: source-generators emit *.g.cs and *.Designer.cs.
        if (filePath.EndsWith(".g.cs", System.StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(".Designer.cs", System.StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(".AssemblyInfo.cs", System.StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string StripComments(string source)
    {
        var noBlockComments = Regex.Replace(source, "/\\*.*?\\*/", string.Empty, RegexOptions.Singleline);
        // Keep `// intentional` markers intact for the IsIntentionallyMarked
        // probe by preserving comments after this point — we deliberately do
        // NOT strip line comments here.
        return noBlockComments;
    }
}
