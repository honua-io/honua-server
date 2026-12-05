// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Licensing.Abstractions;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;

namespace Honua.Infrastructure.Licensing;

internal sealed class LicenseOperationMiddleware(
    RequestDelegate next,
    ILogger<LicenseOperationMiddleware>? logger = null,
    TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan GraceLogInterval = TimeSpan.FromMinutes(1);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private long _lastGraceLogTicks = long.MinValue;

    public async Task InvokeAsync(HttpContext context, ILicenseOperationPolicy policy)
    {
        if (IsRecoveryOrHealthPath(context.Request.Path))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var licenseCancellation = policy.OperationCancellation;
        if (policy.IsBlocked || licenseCancellation.IsCancellationRequested)
        {
            await DenyAsync(context).ConfigureAwait(false);
            return;
        }

        if (policy.InGracePeriod)
        {
            EmitGraceAdmissionTelemetry(context, policy.GraceDeadline);
        }

        if (!licenseCancellation.CanBeCanceled)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        await InvokeWithLicenseCancellationAsync(context, licenseCancellation).ConfigureAwait(false);
    }

    private static bool IsRecoveryOrHealthPath(PathString path)
        // Recovery and health remain reachable; authorization on these routes still applies.
        => path.StartsWithSegments("/healthz") ||
           path.StartsWithSegments("/api/v1/admin/license") ||
           path.StartsWithSegments("/api/v1/admin/licenses") ||
           path.StartsWithSegments("/api/v1/admin/auth");

    private void EmitGraceAdmissionTelemetry(HttpContext context, DateTimeOffset? graceDeadline)
    {
        var protocol = IsGrpcRequest(context.Request) ? "grpc" : "http";
        LicenseTelemetry.RecordGraceRequestAdmitted(protocol);

        var activeLogger = logger ?? context.RequestServices?.GetService<ILogger<LicenseOperationMiddleware>>();
        if (activeLogger is null || !ShouldLogGraceAdmission())
        {
            return;
        }

        LicenseRuntimeLog.GraceRequestAdmitted(
            activeLogger,
            context.Request.Path.Value ?? "/",
            graceDeadline);
    }

    private bool ShouldLogGraceAdmission()
    {
        var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        var previous = Volatile.Read(ref _lastGraceLogTicks);
        if (previous != long.MinValue && nowTicks - previous < GraceLogInterval.Ticks)
        {
            return false;
        }

        return Interlocked.CompareExchange(ref _lastGraceLogTicks, nowTicks, previous) == previous;
    }

    private async Task InvokeWithLicenseCancellationAsync(HttpContext context, CancellationToken licenseCancellation)
    {
        var original = context.RequestAborted;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(original, licenseCancellation);
        using var abortStreaming = licenseCancellation.Register(() =>
        {
            if (context.Response.HasStarted)
            {
                context.Abort();
            }
        });
        var writingDenial = false;
        context.Response.OnStarting(() =>
        {
            if (!writingDenial)
            {
                licenseCancellation.ThrowIfCancellationRequested();
            }
            return Task.CompletedTask;
        });
        context.RequestAborted = linked.Token;
        try
        {
            await next(context).ConfigureAwait(false);
            if (licenseCancellation.IsCancellationRequested)
            {
                writingDenial = true;
                context.RequestAborted = original;
                await DenyAsync(context).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (licenseCancellation.IsCancellationRequested && !original.IsCancellationRequested)
        {
            writingDenial = true;
            context.RequestAborted = original;
            await DenyAsync(context).ConfigureAwait(false);
        }
        finally
        {
            context.RequestAborted = original;
        }
    }

    private static bool IsGrpcRequest(HttpRequest request)
        => request.ContentType?.StartsWith("application/grpc", StringComparison.OrdinalIgnoreCase) == true;

    private static async Task DenyAsync(HttpContext context)
    {
        var isGrpc = IsGrpcRequest(context.Request);
        LicenseTelemetry.RecordRequestDenied(isGrpc ? "grpc" : "http");

        if (context.Response.HasStarted)
        {
            // Never finish a streamed partial read/export as a successful response.
            context.Abort();
            return;
        }
        HttpResponseClearHelper.ClearPreservingCorsHeaders(context.Response);
        if (isGrpc)
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/grpc";
            context.Response.ContentLength = 0;
            context.Response.Headers["grpc-status"] = "9"; // FAILED_PRECONDITION
            context.Response.Headers["grpc-message"] = "License unavailable or expired. Renew the configured license; re-validation runs every minute, or restart.";
            return;
        }
        await StandardErrorHelpers.CreatePaymentRequired(context,
            "License unavailable or expired. Renew the configured license; re-validation runs every minute, or restart.")
            .ExecuteAsync(context).ConfigureAwait(false);
    }
}
