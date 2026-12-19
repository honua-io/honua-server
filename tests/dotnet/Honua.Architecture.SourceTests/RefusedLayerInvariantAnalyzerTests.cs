// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Honua.Architecture.Tests;

public sealed class RefusedLayerInvariantAnalyzerTests
{
    private static readonly MetadataReference[] CommonReferences = BuildCommonReferences();

    private const string StubTypesSource = """
        using System;
        using System.Threading.Tasks;

        [AttributeUsage(AttributeTargets.Method)]
        public sealed class MapsResourceAccessDeniedAttribute : Attribute { }

        [AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
        public sealed class ChecksFieldMaskAtCallerAttribute : Attribute { }

        public interface IResult { }
        public sealed class FakeResult : IResult { }
        public sealed class ODataBatchResponseItem { }
        public sealed class RpcException : Exception { public RpcException(string msg) : base(msg) { } }
        public sealed class ResourceAccessDeniedException : Exception { }
        public sealed class HttpResponse { public int StatusCode { get; set; } }
        public sealed class HttpContext { public HttpResponse Response { get; } = new(); }

        public static class Results
        {
            public static IResult StatusCode(int code) => new FakeResult();
        }

        public static class StandardErrorHelpers
        {
            public static IResult CreateFromException(HttpContext ctx, Exception ex) => new FakeResult();
            public static IResult CreateQueryFailure(HttpContext ctx, Exception ex, string msg) => new FakeResult();
            public static IResult CreateReadFailure(HttpContext ctx, Exception ex, string msg) => new FakeResult();
        }

        public static class ODataUtilityService
        {
            public static IResult CreateODataFailure(HttpContext ctx, Exception ex, string msg) => new FakeResult();
        }

        public static class ExceptionMapper
        {
            public static (int StatusCode, string Detail) Map(Exception ex) => (500, "err");
            public static bool IsLayerSourceRefusal(Exception ex) => false;
        }

        public interface IFieldMaskSource { Task ResolveAsync(); }
        public interface IFeatureReader { Task QueryAsync(); }
        public interface ISpatialAnalyticsReader { Task QueryAsync(); }
        public static class ProtocolEditGate { public static Task ApplyAsync() => Task.CompletedTask; }
        public static class OgcFeatureEditGate { public static Task PrepareAsync() => Task.CompletedTask; }
        public static class PrintingToolsRequestHandlers { public static Task BuildLegendEntriesAsync() => Task.CompletedTask; }

        public static class AccessPolicyHelpers
        {
            public static Task EvaluateResourceAccessAsync() => Task.CompletedTask;
            public static Task<bool> IsResourceAccessibleAsync() => Task.FromResult(true);
        }

        public static class CallerVisibleSchema
        {
            public static Task HideMaskedFieldsAsync() => Task.CompletedTask;
            public static Task HideMaskedFieldsUnlessRefusedAsync() => Task.CompletedTask;
        }

        public static class GeoServicesWithheldFields
        {
            public static Task HideMaskedFieldsAsync() => Task.CompletedTask;
        }
        """;

    private const string BroadCatchFlaggedSource = """
        using System;
        using System.Threading.Tasks;

        public sealed class BadHandlers
        {
            private readonly IFieldMaskSource _mask = null!;
            private readonly IFeatureReader _reader = null!;
            private readonly ISpatialAnalyticsReader _analytics = null!;

            public async Task<IResult> DirectMaskSwallow(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception) { return Results.StatusCode(500); }
            }

            public async Task<IResult> OomOnlyFilter(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { return Results.StatusCode(500); }
            }

            public async Task<IResult> PositiveAllowlistIncludesRefusal(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (ex is ArgumentException or ResourceAccessDeniedException) { return Results.StatusCode(500); }
            }

            public async Task<IResult> ConditionalMapperOnly(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    if (ExceptionMapper.IsLayerSourceRefusal(ex))
                    {
                        var mapped = ExceptionMapper.Map(ex);
                        return Results.StatusCode(mapped.StatusCode);
                    }

                    return Results.StatusCode(500);
                }
            }

            public async Task<IResult> FilteredSiblingCatch(HttpContext ctx, bool flag)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (ResourceAccessDeniedException) when (flag) { return Results.StatusCode(403); }
                catch (Exception) { return Results.StatusCode(500); }
            }

            public async Task<ODataBatchResponseItem> BareCatchBatch()
            {
                try { await _reader.QueryAsync(); return new ODataBatchResponseItem(); }
                catch { return new ODataBatchResponseItem(); }
            }

            public async Task ThrowsRpcException()
            {
                try { await _analytics.QueryAsync(); }
                catch (Exception) { throw new RpcException("boom"); }
            }

            public async Task WritesStatusCode(HttpContext ctx)
            {
                try { await ProtocolEditGate.ApplyAsync(); }
                catch (Exception) { ctx.Response.StatusCode = 500; }
            }

            public async Task<IResult> OneHopLocalHelper(HttpContext ctx)
            {
                try { await ResolveLocalAsync(); return Results.StatusCode(200); }
                catch (Exception) { return Results.StatusCode(500); }
            }

            public async Task<IResult> OgcGateBoundary(HttpContext ctx)
            {
                try { await OgcFeatureEditGate.PrepareAsync(); return Results.StatusCode(200); }
                catch (Exception) { return Results.StatusCode(500); }
            }

            public async Task<IResult> PrintingBoundary(HttpContext ctx)
            {
                try { await PrintingToolsRequestHandlers.BuildLegendEntriesAsync(); return Results.StatusCode(200); }
                catch (Exception) { return Results.StatusCode(500); }
            }

            public async Task<IResult> ExcludedWithOrStillAllowsRefusal(HttpContext ctx, bool log)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (ex is not ResourceAccessDeniedException || log) { return Results.StatusCode(500); }
            }

            public async Task<IResult> CallerVisibleBoundary(HttpContext ctx)
            {
                try { await CallerVisibleSchema.HideMaskedFieldsAsync(); return Results.StatusCode(200); }
                catch (Exception) { return Results.StatusCode(500); }
            }

            private Task ResolveLocalAsync() => _mask.ResolveAsync();
        }
        """;

    private const string BroadCatchSafeSource = """
        using System;
        using System.Threading.Tasks;

        public sealed class GoodHandlers
        {
            private readonly IFieldMaskSource _mask = null!;

            private static IResult CreateReaderFailureResult(HttpContext ctx, string op, Exception ex) => Results.StatusCode(500);
            private static IResult MapEnrichmentExecutionFailure(HttpContext ctx, Exception ex) => Results.StatusCode(500);

            [MapsResourceAccessDenied]
            private static IResult MapCustomFailure(Exception ex) => Results.StatusCode(403);

            public async Task<IResult> SiblingCatch(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (ResourceAccessDeniedException) { return Results.StatusCode(403); }
                catch (Exception) { return Results.StatusCode(500); }
            }

            public async Task<IResult> ExcludedInNotOrFilter(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (ex is not (OutOfMemoryException or ResourceAccessDeniedException)) { return Results.StatusCode(500); }
            }

            public async Task<IResult> ExcludedWithAndFilter(HttpContext ctx, bool log)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (ex is not ResourceAccessDeniedException && log) { return Results.StatusCode(500); }
            }

            public async Task<IResult> SafePositiveAllowlist(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (ex is ArgumentException or FormatException) { return Results.StatusCode(400); }
            }

            public async Task Rethrows()
            {
                try { await _mask.ResolveAsync(); }
                catch (Exception) { throw; }
            }

            public async Task<IResult> UsesCreateFromException(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return StandardErrorHelpers.CreateFromException(ctx, ex); }
            }

            public async Task<IResult> UsesCreateQueryFailure(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return StandardErrorHelpers.CreateQueryFailure(ctx, ex, "q"); }
            }

            public async Task<IResult> UsesCreateReadFailure(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return StandardErrorHelpers.CreateReadFailure(ctx, ex, "r"); }
            }

            public async Task<IResult> UsesODataFailure(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return ODataUtilityService.CreateODataFailure(ctx, ex, "o"); }
            }

            public async Task<IResult> UsesExceptionMapper(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { var m = ExceptionMapper.Map(ex); return Results.StatusCode(m.StatusCode); }
            }

            public async Task<IResult> UsesReaderFailureHelper(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return CreateReaderFailureResult(ctx, "op", ex); }
            }

            public async Task<IResult> UsesEnrichmentHelper(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return MapEnrichmentExecutionFailure(ctx, ex); }
            }

            public async Task<IResult> UsesAttributedMapper(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return MapCustomFailure(ex); }
            }

            public async Task<IResult> ExplicitAllowComment(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                // honua-allow: HN0006a intentional fallback for legacy endpoint
                catch (Exception) { return Results.StatusCode(500); }
            }

            public async Task<IResult> NegatedIsExpression(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (!(ex is ResourceAccessDeniedException)) { return Results.StatusCode(500); }
            }

            public async Task<IResult> SingleIsAllowlist(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (ex is ArgumentException) { return Results.StatusCode(400); }
            }

            public IResult PureParserTry()
            {
                try { _ = int.Parse("42"); return Results.StatusCode(200); }
                catch (Exception) { return Results.StatusCode(400); }
            }
        }
        """;

    private const string FieldMaskFlaggedSource = """
        using System.Threading.Tasks;

        public sealed class UncheckedAccessService
        {
            public async Task EvaluateWithoutMask()
            {
                await AccessPolicyHelpers.EvaluateResourceAccessAsync();
            }

            public async Task<bool> IsAccessibleWithoutMask()
            {
                return await AccessPolicyHelpers.IsResourceAccessibleAsync();
            }
        }
        """;

    private const string FieldMaskSafeSource = """
        using System.Threading.Tasks;

        public sealed class CheckedAccessService
        {
            private readonly IFieldMaskSource _mask = null!;

            public async Task UsesUnlessRefused()
            {
                await AccessPolicyHelpers.EvaluateResourceAccessAsync();
                await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync();
            }

            public async Task UsesHideMaskedFields()
            {
                await AccessPolicyHelpers.IsResourceAccessibleAsync();
                await CallerVisibleSchema.HideMaskedFieldsAsync();
            }

            public async Task UsesGeoServicesWithheld()
            {
                await AccessPolicyHelpers.IsResourceAccessibleAsync();
                await GeoServicesWithheldFields.HideMaskedFieldsAsync();
            }

            public async Task UsesFieldMaskSource()
            {
                await AccessPolicyHelpers.EvaluateResourceAccessAsync();
                await _mask.ResolveAsync();
            }

            [ChecksFieldMaskAtCaller]
            public async Task DelegatedToCaller()
            {
                await AccessPolicyHelpers.EvaluateResourceAccessAsync();
            }

            public async Task AllowedByComment()
            {
                // honua-allow: HN0006b raster metadata only
                await AccessPolicyHelpers.IsResourceAccessibleAsync();
            }
        }

        public sealed class Wcs20Handler
        {
            public Task EvaluateRaster() => AccessPolicyHelpers.EvaluateResourceAccessAsync();
        }
        """;

    [Fact]
    public async Task HN0006a_BroadCatchAtRefusalBoundary_FlagsAllUnsafePatterns()
    {
        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = BroadCatchFlaggedSource, AssemblyName = "Honua.Protocols.OgcApi" });
        var hn0006a = diagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId).ToArray();

        Assert.Equal(13, hn0006a.Length);
        Assert.All(hn0006a, d => Assert.Equal(DiagnosticSeverity.Info, d.Severity));
        var messages = hn0006a.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();
        Assert.Contains(messages, m => m.Contains("'DirectMaskSwallow'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'ConditionalMapperOnly'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'FilteredSiblingCatch'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'OneHopLocalHelper'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HN0006a_BroadCatchSafePatterns_ProducesZeroDiagnostics()
    {
        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = BroadCatchSafeSource, AssemblyName = "Honua.Server" });
        var hn0006a = diagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId).ToArray();

        Assert.Empty(hn0006a);
    }

    [Fact]
    public async Task HN0006a_AssemblyAndPathGating_RestrictsToTargetAssemblies()
    {
        var coreDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = BroadCatchFlaggedSource, AssemblyName = "Honua.Core" });
        Assert.Empty(coreDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId));

        var hostingDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = BroadCatchFlaggedSource, AssemblyName = "Honua.Hosting" });
        Assert.Empty(hostingDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId));

        var testAsmDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = BroadCatchFlaggedSource, AssemblyName = "Honua.Server.Tests" });
        Assert.Empty(testAsmDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId));

        var testPathDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = BroadCatchFlaggedSource, AssemblyName = "Honua.Ai", FilePath = "/repo/tests/dotnet/Sample.cs" });
        Assert.Empty(testPathDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId));

        var ioDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = BroadCatchFlaggedSource, AssemblyName = "Honua.Io" });
        Assert.Equal(13, ioDiagnostics.Count(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId));
    }

    [Fact]
    public async Task HN0006b_AccessCheckWithoutMask_FlagsMissingFieldMaskCalls()
    {
        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = FieldMaskFlaggedSource, AssemblyName = "Honua.Protocols.OData" });
        var hn0006b = diagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId).ToArray();

        Assert.Equal(2, hn0006b.Length);
        Assert.All(hn0006b, d => Assert.Equal(DiagnosticSeverity.Info, d.Severity));
        var messages = hn0006b.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();
        Assert.Contains(messages, m => m.Contains("'EvaluateResourceAccessAsync'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'IsResourceAccessibleAsync'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HN0006b_AccessCheckSafePatternsAndAllowlists_ProducesZeroDiagnostics()
    {
        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = FieldMaskSafeSource, AssemblyName = "Honua.Hosting" });
        Assert.Empty(diagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId));

        var helperFileDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest
        {
            Source = FieldMaskFlaggedSource,
            AssemblyName = "Honua.Hosting",
            FilePath = "/repo/src/Honua.Hosting/Features/Authentication/AccessPolicyHelpers.cs",
        });
        Assert.Empty(helperFileDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId));

        var callerSchemaFileDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest
        {
            Source = FieldMaskFlaggedSource,
            AssemblyName = "Honua.Hosting",
            FilePath = "/repo/src/Honua.Hosting/Features/Authentication/CallerVisibleSchema.cs",
        });
        Assert.Empty(callerSchemaFileDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId));
    }

    [Fact]
    public async Task HN0006b_AssemblyAndPathGating_RestrictsToTargetAssemblies()
    {
        var hostingDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = FieldMaskFlaggedSource, AssemblyName = "Honua.Hosting" });
        Assert.Equal(2, hostingDiagnostics.Count(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId));

        var coreDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = FieldMaskFlaggedSource, AssemblyName = "Honua.Core" });
        Assert.Empty(coreDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId));

        var importDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = FieldMaskFlaggedSource, AssemblyName = "Honua.Import" });
        Assert.Empty(importDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId));

        var testPathDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = FieldMaskFlaggedSource, AssemblyName = "Honua.Server", FilePath = "/repo/tests/Sample.cs" });
        Assert.Empty(testPathDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId));
    }

    private sealed record AnalyzerRunRequest
    {
        public required string Source { get; init; }
        public string AssemblyName { get; init; } = "Honua.Server";
        public string FilePath { get; init; } = "/repo/src/Sample.cs";
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(AnalyzerRunRequest request)
    {
        var stubsTree = CSharpSyntaxTree.ParseText(StubTypesSource, path: "/repo/src/Stubs.cs");
        var sourceTree = CSharpSyntaxTree.ParseText(request.Source, path: request.FilePath);
        var compilation = CSharpCompilation.Create(
            request.AssemblyName,
            [stubsTree, sourceTree],
            CommonReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        return await compilation
            .WithAnalyzers([new RefusedLayerInvariantAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
    }

    private static MetadataReference[] BuildCommonReferences()
    {
        var assemblies = new[]
        {
            typeof(object).Assembly,
            typeof(Task).Assembly,
            typeof(ImmutableArray<>).Assembly,
            typeof(System.Runtime.AssemblyTargetedPatchBandAttribute).Assembly,
        };

        var paths = assemblies
            .Select(a => a.Location)
            .Append(AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "System.Runtime").Location)
            .Append(AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "System.Collections").Location)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return paths.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray();
    }
}
