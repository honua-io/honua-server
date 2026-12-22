// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Analyzers;
using Microsoft.CodeAnalysis;
using Xunit;
using static Honua.Architecture.Tests.RefusedLayerAnalyzerTestHarness;

namespace Honua.Architecture.Tests;

public sealed class RefusedLayerBroadCatchAnalyzerTests
{
    private const string BroadCatchFlaggedSource = """
        using System;
        using System.Runtime.Serialization;
        using System.Threading.Tasks;
        using Grpc.Core;
        using Honua.Core.Exceptions;
        using Honua.Infrastructure.Models;
        using Microsoft.AspNetCore.Http;

        public sealed class BadHandlers
        {
            private readonly IFieldMaskSource _mask = null!;
            private readonly IFeatureReader _reader = null!;
            private readonly ISpatialAnalyticsReader _analytics = null!;

            private static IResult CreateReaderFailureResult(HttpContext ctx, string op, Exception ex) => Results.StatusCode(500);
            private static IResult MapEnrichmentExecutionFailure(HttpContext ctx, Exception ex) => Results.StatusCode(500);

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

            public async Task<IResult> PositiveAllowlistDerivedRefusal(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (ex is DerivedRefusalException) { return Results.StatusCode(500); }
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

            public async Task<IResult> DerivedSiblingCatchOnly(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (DerivedRefusalException) { return Results.StatusCode(403); }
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

            public async Task<IResult> UsesUnsafeCreateReadFailure(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return StandardErrorHelpers.CreateReadFailure(ctx, ex, "r"); }
            }

            public async Task<IResult> UsesUnsafeReaderFailureHelper(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return CreateReaderFailureResult(ctx, "op", ex); }
            }

            public async Task<IResult> UsesUnsafeEnrichmentHelper(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return MapEnrichmentExecutionFailure(ctx, ex); }
            }

            public async Task<IResult> UnrelatedVariableFilter(HttpContext ctx, Exception other)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (other is TimeoutException) { return Results.StatusCode(500); }
            }

            public async Task<IResult> InnerExceptionTypeFilter(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (ex.InnerException is FormatException) { return Results.StatusCode(500); }
            }

            public async Task<IResult> InnerExceptionNegatedFilter(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (ex.InnerException is not ResourceAccessDeniedException) { return Results.StatusCode(500); }
            }

            public async Task<IResult> InterfacePositiveFilter(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (ex is ISerializable) { return Results.StatusCode(500); }
            }

            public async Task<IResult> UnnamedCatchUnrelatedFilter(HttpContext ctx, Exception other)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception) when (other is TimeoutException) { return Results.StatusCode(500); }
            }

            public async Task<IResult> WrongNamespaceSiblingCatch(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (OtherExceptions.ResourceAccessDeniedException) { return Results.StatusCode(403); }
                catch (Exception) { return Results.StatusCode(500); }
            }

            public async Task<IResult> WrongNamespaceNegatedFilter(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (ex is not OtherExceptions.ResourceAccessDeniedException) { return Results.StatusCode(500); }
            }

            public async Task<IResult> DiscardedStandardErrorMapper(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    _ = StandardErrorHelpers.CreateFromException(ctx, ex);
                    return Results.StatusCode(500);
                }
            }

            public async Task<IResult> OverwrittenMapperResult(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateFromException(ctx, ex);
                    result = Results.StatusCode(500);
                    return result;
                }
            }

            public async Task<IResult> ExceptionMapperDetailOnly(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    var mapped = ExceptionMapper.Map(ex);
                    _ = mapped.Detail;
                    return Results.StatusCode(500);
                }
            }

            public async Task<IResult> DiscardedExceptionMapper(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    _ = ExceptionMapper.Map(ex);
                    return Results.StatusCode(500);
                }
            }

            public async Task<IResult> ConditionalBypassBeforeMapperReturn(HttpContext ctx, bool flag)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateFromException(ctx, ex);
                    if (flag)
                    {
                        return Results.StatusCode(500);
                    }

                    return result;
                }
            }

            public async Task<IResult> WrongNamespaceCanonicalMapper(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return WrongMappers.StandardErrorHelpers.CreateFromException(ctx, ex); }
            }

            public async Task<IResult> TernaryDropsMapperResult(HttpContext ctx, bool flag)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateFromException(ctx, ex);
                    return flag ? result : Results.StatusCode(500);
                }
            }

            public async Task BypassThrowRpcExceptionAfterExceptionMapper(bool flag)
            {
                try { await _mask.ResolveAsync(); }
                catch (Exception ex)
                {
                    var mapped = ExceptionMapper.Map(ex);
                    if (flag)
                    {
                        throw new RpcException(new Status(StatusCode.Internal, "internal"));
                    }

                    throw new RpcException(new Status((StatusCode)mapped.StatusCode, mapped.Detail));
                }
            }

            public async Task RpcExceptionStatusInMessageOnly()
            {
                try { await _mask.ResolveAsync(); }
                catch (Exception ex)
                {
                    var mapped = ExceptionMapper.Map(ex);
                    throw new RpcException(new Status(StatusCode.Internal, mapped.StatusCode.ToString()));
                }
            }

            public async Task ContinueSkipsExecuteAsync(HttpContext ctx, bool flag)
            {
                foreach (var _ in Array.Empty<int>())
                {
                    try { await _mask.ResolveAsync(); }
                    catch (Exception ex)
                    {
                        var result = StandardErrorHelpers.CreateQueryFailure(ctx, ex, "q");
                        if (flag)
                        {
                            continue;
                        }

                        await result.ExecuteAsync(ctx);
                    }
                }
            }

            public async Task BreakSkipsExecuteAsync(HttpContext ctx, bool flag)
            {
                foreach (var _ in Array.Empty<int>())
                {
                    try { await _mask.ResolveAsync(); }
                    catch (Exception ex)
                    {
                        var result = StandardErrorHelpers.CreateQueryFailure(ctx, ex, "q");
                        if (flag)
                        {
                            break;
                        }

                        await result.ExecuteAsync(ctx);
                    }
                }
            }

            public async System.Collections.Generic.IAsyncEnumerable<int> YieldBreakSkipsExecuteAsync(HttpContext ctx, bool flag)
            {
                try { await _mask.ResolveAsync(); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateQueryFailure(ctx, ex, "q");
                    if (flag)
                    {
                        yield break;
                    }

                    await result.ExecuteAsync(ctx);
                }

                yield return 1;
            }

            public async Task BypassStatusCodeWriteBeforeExecuteAsync(HttpContext ctx, bool flag)
            {
                try { await _mask.ResolveAsync(); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateQueryFailure(ctx, ex, "q");
                    if (flag)
                    {
                        ctx.Response.StatusCode = 500;
                        return;
                    }

                    await result.ExecuteAsync(ctx);
                }
            }

            public async Task LoopExecuteAsyncDoesNotPropagate(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateQueryFailure(ctx, ex, "q");
                    foreach (var _ in Array.Empty<int>())
                    {
                        await result.ExecuteAsync(ctx);
                    }

                    ctx.Response.StatusCode = 500;
                }
            }

            public async Task<IResult> CoalesceExceptionMapperDoesNotPropagate(HttpContext ctx, int? existing)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return Results.StatusCode(existing ?? ExceptionMapper.Map(ex).StatusCode); }
            }

            public async Task<IResult> LambdaReassignmentOfMapperResult(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateFromException(ctx, ex);
                    Action overwrite = () => result = Results.StatusCode(500);
                    overwrite();
                    return result;
                }
            }

            public async Task<IResult> DeconstructionReassignmentOfMapperResult(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateFromException(ctx, ex);
                    (result, _) = (Results.StatusCode(500), 0);
                    return result;
                }
            }

            public async Task<IResult> RefAliasOfMapperResult(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateFromException(ctx, ex);
                    ref var alias = ref result;
                    alias = Results.StatusCode(500);
                    return result;
                }
            }

            public async Task<IResult> LocalCoalesceExceptionMapperDoesNotPropagate(HttpContext ctx, int? existing)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    var mapped = ExceptionMapper.Map(ex);
                    return Results.StatusCode(existing ?? mapped.StatusCode);
                }
            }

            public async Task BareReturnBeforeExecuteAsync(HttpContext ctx, bool flag)
            {
                try { await _mask.ResolveAsync(); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateQueryFailure(ctx, ex, "q");
                    if (flag)
                    {
                        return;
                    }

                    await result.ExecuteAsync(ctx);
                }
            }

            public async Task<IResult> OkWithMappedStatusCodeInBody(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return Results.Ok(ExceptionMapper.Map(ex).StatusCode); }
            }

            public async Task<IResult> StatusCodeReadIntoBodyWithHardcoded500(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    var mapped = ExceptionMapper.Map(ex);
                    return Results.Json(new { code = mapped.StatusCode }, statusCode: 500);
                }
            }

            public async Task FakeExecuteAsyncExtensionDoesNotPropagate(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateQueryFailure(ctx, ex, "q");
                    await result.ExecuteAsync(ctx, 0);
                    ctx.Response.StatusCode = 500;
                }
            }

            private Task ResolveLocalAsync() => _mask.ResolveAsync();
        }
        """;

    private const string BroadCatchSafeSource = """
        using System;
        using System.Runtime.Serialization;
        using System.Threading.Tasks;
        using Grpc.Core;
        using Honua.Core.Exceptions;
        using Honua.Infrastructure.Models;
        using Honua.Protocols.OData.Services;
        using Microsoft.AspNetCore.Http;

        public sealed class GoodHandlers
        {
            private readonly IFieldMaskSource _mask = null!;

            [MapsResourceAccessDenied]
            private static IResult MapCustomFailure(Exception ex) => Results.StatusCode(403);

            [MapsResourceAccessDenied]
            private static Task<IResult> MapCustomFailureAsync(Exception ex) => Task.FromResult(Results.StatusCode(403));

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

            public async Task<IResult> UsesStoredCreateFromException(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateFromException(ctx, ex);
                    return result;
                }
            }

            public async Task UsesExecutedCreateQueryFailure(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateQueryFailure(ctx, ex, "q");
                    await result.ExecuteAsync(ctx);
                }
            }

            public async Task<IResult> UsesDirectExceptionMapperStatusCode(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return Results.StatusCode(ExceptionMapper.Map(ex).StatusCode); }
            }

            public async Task UsesRpcExceptionWithMappedStatusCode()
            {
                try { await _mask.ResolveAsync(); }
                catch (Exception ex)
                {
                    var mapped = ExceptionMapper.Map(ex);
                    throw new RpcException(new Status((StatusCode)mapped.StatusCode, mapped.Detail));
                }
            }

            public async Task UsesDirectExceptionMapperStatusCodeInRpcException()
            {
                try { await _mask.ResolveAsync(); }
                catch (Exception ex) { throw new RpcException(new Status((StatusCode)ExceptionMapper.Map(ex).StatusCode, "err")); }
            }

            public async Task UsesBareReturnAfterExecuteAsync(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateQueryFailure(ctx, ex, "q");
                    await result.ExecuteAsync(ctx);
                    return;
                }
            }

            public async Task UsesNestedBareReturnAndCatchLocalBreakAfterExecuteAsync(HttpContext ctx, bool flag)
            {
                try { await _mask.ResolveAsync(); }
                catch (Exception ex)
                {
                    var result = StandardErrorHelpers.CreateQueryFailure(ctx, ex, "q");
                    await result.ExecuteAsync(ctx);
                    switch (flag)
                    {
                        case true:
                            break;
                        default:
                            return;
                    }
                }
            }

            public async Task<IResult> UsesMappedStatusCodeInBodyAndStatusCode(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    var mapped = ExceptionMapper.Map(ex);
                    return Results.Json(new { code = mapped.StatusCode }, statusCode: mapped.StatusCode);
                }
            }

            public async Task<IResult> UsesReturnAwaitAttributedAsyncMapper()
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return await MapCustomFailureAsync(ex); }
            }

            public async Task<IResult> UsesCanonicalMapperInBothBranches(HttpContext ctx, bool flag)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex)
                {
                    if (flag)
                    {
                        return ODataUtilityService.CreateODataFailure(ctx, ex, "o");
                    }

                    return StandardErrorHelpers.CreateFromException(ctx, ex);
                }
            }

            public async Task<IResult> UsesCastWrappedCanonicalMapper(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) { return (IResult)StandardErrorHelpers.CreateFromException(ctx, ex); }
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

            public async Task<IResult> NegatedBaseInterfaceFilter(HttpContext ctx)
            {
                try { await _mask.ResolveAsync(); return Results.StatusCode(200); }
                catch (Exception ex) when (ex is not ISerializable) { return Results.StatusCode(500); }
            }

            public IResult PureParserTry()
            {
                try { _ = int.Parse("42"); return Results.StatusCode(200); }
                catch (Exception) { return Results.StatusCode(400); }
            }
        }
        """;

    [Fact]
    public async Task HN0006a_BroadCatchAtRefusalBoundary_FlagsAllUnsafePatterns()
    {
        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = BroadCatchFlaggedSource, AssemblyName = "Honua.Protocols.OgcApi" });
        var hn0006a = diagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId).ToArray();

        Assert.Equal(48, hn0006a.Length);
        Assert.All(hn0006a, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
        var messages = hn0006a.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();
        Assert.Contains(messages, m => m.Contains("'DirectMaskSwallow'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'PositiveAllowlistDerivedRefusal'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'DerivedSiblingCatchOnly'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'ConditionalMapperOnly'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'FilteredSiblingCatch'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'OneHopLocalHelper'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'UsesUnsafeCreateReadFailure'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'UsesUnsafeReaderFailureHelper'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'UsesUnsafeEnrichmentHelper'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'UnrelatedVariableFilter'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'InnerExceptionTypeFilter'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'InnerExceptionNegatedFilter'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'InterfacePositiveFilter'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'UnnamedCatchUnrelatedFilter'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'WrongNamespaceSiblingCatch'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'WrongNamespaceNegatedFilter'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'DiscardedStandardErrorMapper'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'OverwrittenMapperResult'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'ExceptionMapperDetailOnly'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'DiscardedExceptionMapper'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'ConditionalBypassBeforeMapperReturn'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'WrongNamespaceCanonicalMapper'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'TernaryDropsMapperResult'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'BypassThrowRpcExceptionAfterExceptionMapper'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'BypassStatusCodeWriteBeforeExecuteAsync'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'LoopExecuteAsyncDoesNotPropagate'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'CoalesceExceptionMapperDoesNotPropagate'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'LambdaReassignmentOfMapperResult'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'DeconstructionReassignmentOfMapperResult'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'RefAliasOfMapperResult'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'LocalCoalesceExceptionMapperDoesNotPropagate'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'BareReturnBeforeExecuteAsync'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'OkWithMappedStatusCodeInBody'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'RpcExceptionStatusInMessageOnly'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'ContinueSkipsExecuteAsync'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'BreakSkipsExecuteAsync'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'YieldBreakSkipsExecuteAsync'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'StatusCodeReadIntoBodyWithHardcoded500'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'FakeExecuteAsyncExtensionDoesNotPropagate'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HN0006a_BroadCatchSafePatterns_ProducesZeroDiagnostics()
    {
        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = BroadCatchSafeSource, AssemblyName = "Honua.Server" });
        var hn0006a = diagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId).ToArray();

        Assert.Empty(hn0006a);
    }

    [Fact]
    public async Task HN0006a_PartialClassHelperInSecondFile_IsFlagged()
    {
        const string mainPart = """
            using System;
            using System.Threading.Tasks;
            using Microsoft.AspNetCore.Http;

            public sealed partial class SplitHandler
            {
                private readonly IFeatureReader _reader = null!;

                public async Task<IResult> HandleAsync()
                {
                    try { await ReadViaOtherPartAsync(); return Results.StatusCode(200); }
                    catch (Exception) { return Results.StatusCode(500); }
                }
            }
            """;

        const string helperPart = """
            using System.Threading.Tasks;

            public sealed partial class SplitHandler
            {
                private Task ReadViaOtherPartAsync() => _reader.QueryAsync();
            }
            """;

        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest
        {
            Source = mainPart,
            FilePath = "/repo/src/SplitHandler.cs",
            AdditionalFiles = [("/repo/src/SplitHandler.Helpers.cs", helperPart)],
        });

        var hit = Assert.Single(diagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId));
        Assert.Contains("'HandleAsync'", hit.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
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
        Assert.Equal(48, ioDiagnostics.Count(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId));
    }
}
