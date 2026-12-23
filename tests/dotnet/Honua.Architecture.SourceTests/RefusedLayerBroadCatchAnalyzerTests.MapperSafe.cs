// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Analyzers;
using Xunit;
using static Honua.Architecture.Tests.RefusedLayerAnalyzerTestHarness;

namespace Honua.Architecture.Tests;

public sealed partial class RefusedLayerBroadCatchAnalyzerTests
{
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
    public async Task HN0006a_MapperPropagationSafePatterns_ProducesZeroDiagnostics()
    {
        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = MapperPropagationSafeSource, AssemblyName = "Honua.Server" });
        var hn0006a = diagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId).ToArray();

        Assert.Empty(hn0006a);
    }
}
