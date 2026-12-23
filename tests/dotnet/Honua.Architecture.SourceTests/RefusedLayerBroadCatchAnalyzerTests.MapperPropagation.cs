// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Analyzers;
using Microsoft.CodeAnalysis;
using Xunit;
using static Honua.Architecture.Tests.RefusedLayerAnalyzerTestHarness;

namespace Honua.Architecture.Tests;

public sealed partial class RefusedLayerBroadCatchAnalyzerTests
{
    private const string MapperPropagationFlaggedSource = """
        using System;
        using System.Threading.Tasks;
        using Grpc.Core;
        using Honua.Infrastructure.Models;
        using Microsoft.AspNetCore.Http;

        public sealed class BadMapperPropagationHandlers
        {
            private readonly IFieldMaskSource _mask = null!;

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
        }
        """;

    private const string MapperPropagationSafeSource = """
        using System;
        using System.Threading.Tasks;
        using Grpc.Core;
        using Honua.Infrastructure.Models;
        using Honua.Protocols.OData.Services;
        using Microsoft.AspNetCore.Http;

        public sealed class GoodMapperPropagationHandlers
        {
            private readonly IFieldMaskSource _mask = null!;

            [MapsResourceAccessDenied]
            private static Task<IResult> MapCustomFailureAsync(Exception ex) => Task.FromResult(Results.StatusCode(403));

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
        }
        """;

    [Fact]
    public async Task HN0006a_MapperPropagationBypassPatterns_FlagsAllUnsafePatterns()
    {
        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = MapperPropagationFlaggedSource, AssemblyName = "Honua.Protocols.OgcApi" });
        var hn0006a = diagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId).ToArray();

        Assert.Equal(23, hn0006a.Length);
        Assert.All(hn0006a, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
        var messages = hn0006a.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();
        Assert.Contains(messages, m => m.Contains("'DiscardedStandardErrorMapper'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'OverwrittenMapperResult'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'ExceptionMapperDetailOnly'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'DiscardedExceptionMapper'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'ConditionalBypassBeforeMapperReturn'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'WrongNamespaceCanonicalMapper'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'TernaryDropsMapperResult'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'BypassThrowRpcExceptionAfterExceptionMapper'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'RpcExceptionStatusInMessageOnly'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'ContinueSkipsExecuteAsync'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'BreakSkipsExecuteAsync'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'YieldBreakSkipsExecuteAsync'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'BypassStatusCodeWriteBeforeExecuteAsync'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'LoopExecuteAsyncDoesNotPropagate'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'CoalesceExceptionMapperDoesNotPropagate'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'LambdaReassignmentOfMapperResult'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'DeconstructionReassignmentOfMapperResult'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'RefAliasOfMapperResult'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'LocalCoalesceExceptionMapperDoesNotPropagate'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'BareReturnBeforeExecuteAsync'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'OkWithMappedStatusCodeInBody'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'StatusCodeReadIntoBodyWithHardcoded500'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'FakeExecuteAsyncExtensionDoesNotPropagate'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HN0006a_MapperPropagationSafePatterns_ProducesZeroDiagnostics()
    {
        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = MapperPropagationSafeSource, AssemblyName = "Honua.Server" });
        var hn0006a = diagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId).ToArray();

        Assert.Empty(hn0006a);
    }

    [Fact]
    public async Task HN0006a_MapperPropagationBypassPatterns_FollowsAssemblyGating()
    {
        var coreDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = MapperPropagationFlaggedSource, AssemblyName = "Honua.Core" });
        Assert.Empty(coreDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId));

        var ioDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = MapperPropagationFlaggedSource, AssemblyName = "Honua.Io" });
        Assert.Equal(23, ioDiagnostics.Count(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId));
    }
}
