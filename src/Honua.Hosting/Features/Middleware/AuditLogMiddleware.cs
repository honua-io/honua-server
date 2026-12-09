// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Infrastructure.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Middleware;

internal sealed class AuditLogMiddleware(RequestDelegate next, IAuditActionResolver actionResolver)
{
    private static readonly AuditActionDescriptor SuccessfulReadDescriptor = new()
    {
        EventType = AuditEventType.DataExport,
        Action = "data.read",
        ResourceType = "http-route",
    };

    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));
    private readonly IAuditActionResolver _actionResolver = actionResolver ?? throw new ArgumentNullException(nameof(actionResolver));

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // An action is recorded at the moment it was requested, so a row the handler writes while the request runs
        // (import.completed) never appears to precede the request that started it (import.started).
        var requestedAt = DateTimeOffset.UtcNow;
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        catch (Exception pipelineException) when (ShouldAuditFailure(context, pipelineException))
        {
            // The operation failed after it was admitted. Record the failure before the
            // exception leaves this middleware — the global exception handler runs further up
            // and maps the response the audit layer would otherwise never see.
            // The record is written with an independent token so a torn-down request still
            // leaves the row behind.
            var faultStatus = ExceptionMapper.Map(pipelineException).StatusCode;
            var faultDescriptor = ResolveDescriptor(context, faultStatus);
            if (faultDescriptor is not null)
            {
                await TryRecordAsync(
                    context,
                    HttpAuditEventFactory.CreateDescriptorEvent(
                        context,
                        faultDescriptor,
                        faultStatus,
                        requestedAt),
                    CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }

        var status = context.Response.StatusCode;

        // Domain-specific authorization seams can emit a richer, stable denial event (resource,
        // operation, and code) before returning 403. Do not duplicate that decision with a
        // second generic auth.denied/matrix event.
        if (status == StatusCodes.Status403Forbidden &&
            AuditContextResolver.IsAuthorizationFailureAudited(context))
        {
            return;
        }

        // The authorization result handler already recorded this request's authentication failure.
        if (status == StatusCodes.Status401Unauthorized &&
            AuditContextResolver.IsAuthenticationFailureAudited(context))
        {
            return;
        }

        var descriptor = ResolveDescriptor(context, status);

        // Nothing to audit: route is not in the matrix and the request did not
        // fail authentication/authorization.
        if (descriptor is null && !HttpAuditEventFactory.IsAuthRejection(status))
        {
            return;
        }

        if (descriptor is not null && IsSupersededByHandlerRecord(context))
        {
            return;
        }

        var auditEvent = descriptor is not null
            ? HttpAuditEventFactory.CreateDescriptorEvent(context, descriptor, status, requestedAt)
            : HttpAuditEventFactory.CreateAuthOutcomeEvent(context, status, requestedAt, includeLineage: true);

        await TryRecordAsync(context, auditEvent, context.RequestAborted).ConfigureAwait(false);
    }

    // The generic admin row, including one renamed after its catalog operation, only stands in for handlers that
    // record nothing themselves.
    private bool IsSupersededByHandlerRecord(HttpContext context)
        => context.RequestServices.GetService<RequestAuditRecords>() is { HasResourceEvent: true }
            && ResolveRoutePattern(context) is { } routePattern
            && _actionResolver.Resolve(context.Request.Method, routePattern) is { } routeDescriptor
            && AdminOperationAuditNames.StandsInForHandler(
                routeDescriptor, context.GetEndpoint()?.Metadata.GetMetadata<IAdminHttpOperationDefinition>());

    // Only faults on a route the coverage matrix classifies are recorded: an unclassified
    // route's exception is already covered by logging/telemetry, and auditing every one of
    // them would let unauthenticated traffic drive audit volume.
    private bool ShouldAuditFailure(HttpContext context, Exception exception)
    {
        if (exception is OutOfMemoryException)
        {
            return false;
        }

        // A caller that hung up mid-request is not a security-relevant operation failure.
        if (exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested)
        {
            return false;
        }

        return context.RequestServices.GetService<IAuditLog>() is not null &&
            ResolveDescriptor(context, ExceptionMapper.Map(exception).StatusCode) is not null;
    }

    private static async Task TryRecordAsync(HttpContext context, AuditEvent auditEvent, CancellationToken cancellationToken)
    {
        var auditLog = context.RequestServices.GetService<IAuditLog>();
        if (auditLog is null)
        {
            return;
        }

        try
        {
            await auditLog.RecordAsync(auditEvent, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            // IAuditLog implementations are expected to swallow their own errors;
            // we add a belt-and-braces catch here so the middleware never throws
            // *after* the response has been written, and never replaces the
            // in-flight exception on the fault path.
        }
    }

    private AuditActionDescriptor? ResolveDescriptor(HttpContext context, int effectiveStatus)
    {
        var routePattern = ResolveRoutePattern(context);
        if (routePattern is null)
        {
            return null;
        }

        var descriptor = _actionResolver.Resolve(context.Request.Method, routePattern)
            ?? ResolveSuccessfulReadDescriptor(context, effectiveStatus);
        if (descriptor is null)
        {
            return null;
        }

        descriptor = AdminOperationAuditNames.Refine(
            descriptor, context.GetEndpoint()?.Metadata.GetMetadata<IAdminHttpOperationDefinition>());

        // Honour the descriptor's success policy: read-style descriptors only
        // emit on failure to avoid flooding the sink on every successful request.
        if (!descriptor.AuditOnSuccess && HttpAuditEventFactory.IsSuccessStatus(effectiveStatus))
        {
            return null;
        }

        return descriptor;
    }

    // With AuditLog:Policy:RecordSuccessfulReads on, a successful read by an authenticated
    // caller on a routed endpoint is recorded as a data access. Anonymous reads are never
    // recorded here, so unauthenticated traffic cannot drive audit volume.
    private static AuditActionDescriptor? ResolveSuccessfulReadDescriptor(HttpContext context, int effectiveStatus)
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            return null;
        }

        if (!HttpAuditEventFactory.IsSuccessStatus(effectiveStatus)
            || context.User?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var policy = AuditInstrumentationServiceCollectionExtensions.CurrentPolicy(
            context.RequestServices.GetService<IOptionsMonitor<AuditPolicyOptions>>());
        return policy.RecordSuccessfulReads ? SuccessfulReadDescriptor : null;
    }

    private static string? ResolveRoutePattern(HttpContext context)
    {
        if (context.GetEndpoint() is RouteEndpoint routeEndpoint)
        {
            return routeEndpoint.RoutePattern.RawText;
        }

        return null;
    }
}

public static class AuditLogMiddlewareExtensions
{
    // Register after correlation-id middleware, after routing, and after authentication so the audit event can stamp the correlation id, the route template, and the resolved principal.
    public static IApplicationBuilder UseHonuaAuditLog(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<AuditLogMiddleware>();
    }
}
