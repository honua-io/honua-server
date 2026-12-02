// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.StudioAiProxy.Abstractions;
using Honua.Ai.StudioAiProxy.Domain;
using Honua.Ai.StudioAiProxy;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Admission;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.RateLimiting;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Security.Admission;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Studio.Ai;

internal static class StudioAiProxyEndpoints
{
    internal static readonly TimeSpan KeepaliveInterval = TimeSpan.FromSeconds(15);

    public static void MapStudioAiProxyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var group = endpoints.MapGroup("/api/v{version:apiVersion}/studio/ai")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Studio", "AI")
            .RequireStudioAiProxyAuthorization();

        group.MapGet("/capabilities", HandleGetCapabilities)
            .WithName("GetStudioAiCapabilities")
            .WithSummary("List the configured Studio AI proxy providers and their capabilities")
            .Produces<ApiResponse<StudioAiCapabilitiesResponse>>();

        group.MapPost("/chat", HandleChat)
            .WithName("StudioAiChat")
            .WithSummary("Proxy a streaming chat turn to a configured AI provider (SSE)")
            // Chat calls fan out to an upstream model provider and can be comparatively expensive;
            // 30/min keeps a single session from exhausting a shared provider budget while staying
            // well above realistic interactive usage. Mirrors the AdminAuthEndpoints precedent of an
            // explicit per-endpoint RateLimitAttribute for a sensitive/expensive surface.
            .WithMetadata(new RateLimitAttribute(30))
            .Accepts<StudioAiChatHttpRequest>("application/json")
            .Produces(StatusCodes.Status200OK, contentType: "text/event-stream")
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status413PayloadTooLarge)
            .Produces(StatusCodes.Status415UnsupportedMediaType)
            .Produces(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status429TooManyRequests)
            .Produces(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> HandleGetCapabilities(
        HttpContext context,
        StudioAiProxyService service,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);
        var capabilities = await service.GetCapabilitiesAsync(cancellationToken).ConfigureAwait(false);
        return Results.Json(
            ApiResponse<StudioAiCapabilitiesResponse>.CreateSuccess(capabilities),
            StudioAiProxyEndpointsJsonContext.Default.ApiResponseStudioAiCapabilitiesResponse);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The prepared call is owned by the await using below the admission try/catch, which returns only when nothing was prepared.")]
    private static async Task<IResult> HandleChat(
        HttpContext context,
        StudioAiProxyService service,
        IOptions<StudioAiProxyConfiguration> options,
        IStudioAuthorizationService authorizationService,
        IAuditLog auditLog,
        ITenantContext tenantContext,
        CancellationToken cancellationToken)
    {
        SetNoStore(context);

        if (!options.Value.Enabled)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Studio assistant is not configured.",
                detail: "Set StudioAiProxy:Enabled to true and configure a tool-capable provider. See the Studio assistant on Bedrock deployment guide for disclosure and invocation admission setup.",
                extensions: new Dictionary<string, object?> { ["code"] = "studio_ai_not_configured" });
        }

        if (!context.Request.HasJsonContentType())
        {
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        var (httpRequest, acceptedRequestJson, requestTooLarge, readError) = await ReadRequestAsync(
            context.Request,
            options.Value.MaxRequestBytes,
            cancellationToken).ConfigureAwait(false);
        if (requestTooLarge)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Studio AI request is too large.");
        }

        if (readError is not null || httpRequest is null)
        {
            return BadRequest(context, readError ?? "Invalid request.", StudioAiProxyService.InvalidRequestCode);
        }

        // Model and output-token limits are operator-controlled provider boundaries: provider
        // credentials may have access to models or token ceilings the deployment did not approve
        // for end users. Admin callers retain explicit overrides, while every non-admin request
        // is pinned to configured limits by omitting both wire-level overrides before dispatch.
        var allowCallerOverrides = authorizationService.IsAdmin(context.User);
        if (httpRequest.Certification is not null && !allowCallerOverrides)
        {
            return Results.Forbid();
        }

        // The tenant is a server-resolved binding, never a wire value, and it is handed to the
        // mapper rather than stitched into a rebuilt request: rebuilding drops the accepted request
        // bytes the transcript signature binds, silently downgrading provenance to a re-serialization.
        string? certificationTenantId = null;
        string? certificationActorId = null;
        if (httpRequest.Certification is not null)
        {
            if (!tenantContext.RequireTenantId(out var tenantId, out _))
            {
                return BadRequest(
                    context,
                    "A resolved tenant is required for a certification request.",
                    StudioAiProxyService.InvalidRequestCode);
            }

            // The signed transcript names its requester so only that actor can present it as proposal evidence.
            certificationActorId = CanonicalSecurityActor.Resolve(context.User)?.ActorId;
            if (string.IsNullOrWhiteSpace(certificationActorId))
            {
                return Results.Forbid();
            }

            certificationTenantId = tenantId;
        }

        var (domainRequest, mappingError) = StudioAiChatRequestMapper.ToDomain(
            httpRequest,
            allowCallerOverrides,
            acceptedRequestJson,
            certificationTenantId,
            certificationActorId);
        if (mappingError is not null || domainRequest is null)
        {
            return BadRequest(context, mappingError ?? "Invalid request.", StudioAiProxyService.InvalidRequestCode);
        }

        if (service.ValidateChatRequest(domainRequest) is { } validationFailure)
        {
            return BadRequest(context, validationFailure.Message, validationFailure.Code);
        }

        var contextFactory = context.RequestServices.GetRequiredService<AiExecutionContextFactory>();
        var executionContext = contextFactory.ForPrincipal(context.User, "studio-chat");
        if (executionContext is null)
            return Results.Forbid();
        if (context.Request.Headers.TryGetValue(McpSessionManager.SessionHeaderName, out var sessionHeader))
        {
            var binding = McpAuthorizationHelper.ResolveSessionBindingKey(context);
            if (sessionHeader.Count != 1 || string.IsNullOrWhiteSpace(sessionHeader[0]) || binding is null)
                return Results.Forbid();
            var sessionId = sessionHeader[0]!;
            var manager = context.RequestServices.GetService<McpSessionManager>();
            var validation = manager is null ? McpSessionValidation.Unknown
                : await manager.ValidateAccessAsync(sessionId, binding, cancellationToken).ConfigureAwait(false);
            if (validation != McpSessionValidation.Valid)
                return validation == McpSessionValidation.Unknown ? Results.NotFound() : Results.Forbid();
            executionContext = contextFactory.ForPrincipal(context.User, "studio-chat", "mcp-session:" + sessionId);
        }
        StudioAiPreparedCall prepared;
        try
        {
            prepared = await service.PrepareChatAsync(domainRequest, executionContext, cancellationToken).ConfigureAwait(false);
        }
        catch (AiAdmissionException ex)
        {
            context.Response.Headers.RetryAfter = ex.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Problem(statusCode: ex.Code is "budget_exceeded" or "concurrency_exceeded" or "ledger_full"
                ? StatusCodes.Status429TooManyRequests : StatusCodes.Status503ServiceUnavailable,
                title: "AI invocation admission is unavailable or denied.",
                // The code is allowlisted and sanitized by AiAdmissionException, so it is safe to return. It
                // lets operators tell "ledger not initialized" or "stopped" from a backend outage.
                extensions: new Dictionary<string, object?> { ["code"] = ex.Code });
        }
        await using var preparedOwner = prepared;

        // Past this point the request names a real, configured provider, so it is safe to commit the
        // SSE response headers: nothing beyond here can still downgrade this into a JSON 4xx (SSE has
        // no way to change the status code after the first byte is written).
        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-store";
        response.Headers.Pragma = "no-cache";
        response.Headers.Expires = "0";
        response.Headers["X-Accel-Buffering"] = "no";

        var summary = new StudioAiProxyCallSummary();
        var startedAt = DateTimeOffset.UtcNow;
        try
        {
            await StreamSseEventsWithKeepaliveAsync(
                response,
                service.StreamPreparedChatAsync(prepared, summary, context.RequestAborted),
                new StudioAiSseStreamOptions(KeepaliveInterval, context.RequestAborted)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Cancellation via request abort (REQ-001): the client disconnected or the browser tab
            // navigated away mid-stream. Not a provider failure — audited as a cancellation, not an
            // error.
            summary.ErrorMessage ??= "Client disconnected.";
            summary.StopReason ??= StudioAiStopReason.Cancelled;
        }
        catch (IOException)
        {
            summary.ErrorMessage ??= "Client disconnected.";
            summary.StopReason ??= StudioAiStopReason.Cancelled;
        }
        finally
        {
            await prepared.DisposeAsync().ConfigureAwait(false);
            // Always audit exactly once per call, even on client disconnect — use CancellationToken.None
            // so an aborted request's audit write is not itself cancelled.
            await RecordAuditAsync(context, (auditLog, summary, startedAt), CancellationToken.None).ConfigureAwait(false);
        }

        return Results.Empty;
    }

    private static async Task<(StudioAiChatHttpRequest? Request, byte[]? AcceptedJson, bool TooLarge, string? Error)> ReadRequestAsync(
        HttpRequest request,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength > maximumBytes)
        {
            return (null, null, true, null);
        }

        await using var body = new MemoryStream(Math.Min(maximumBytes, 64 * 1024));
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await request.Body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (body.Length + read > maximumBytes)
            {
                return (null, null, true, null);
            }

            await body.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        try
        {
            using var document = JsonDocument.Parse(
                body.GetBuffer().AsMemory(0, checked((int)body.Length)),
                new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            if (FindDuplicateProperty(document.RootElement, StringComparer.OrdinalIgnoreCase) is { } duplicate)
            {
                return (null, null, false, $"Duplicate JSON property '{duplicate}' is not allowed.");
            }

            var acceptedRequestJson = Encoding.UTF8.GetBytes(document.RootElement.GetRawText());
            var httpRequest = document.RootElement.Deserialize(
                StudioAiProxyJsonContext.Default.StudioAiChatHttpRequest);
            return httpRequest is null
                ? (null, null, false, "Request body is required.")
                : (httpRequest, acceptedRequestJson, false, null);
        }
        catch (JsonException)
        {
            return (null, null, false, "Request body must be unambiguous valid JSON.");
        }
    }

    private static string? FindDuplicateProperty(JsonElement value, StringComparer comparer)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(comparer);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    return property.Name;
                }

                var nestedComparer = IsOpaqueJsonProperty(property.Name)
                    ? StringComparer.Ordinal
                    : comparer;
                if (FindDuplicateProperty(property.Value, nestedComparer) is { } nested)
                {
                    return nested;
                }
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (FindDuplicateProperty(item, comparer) is { } nested)
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private static bool IsOpaqueJsonProperty(string propertyName)
        => propertyName.Equals("inputSchema", StringComparison.OrdinalIgnoreCase)
            || propertyName.Equals("annotations", StringComparison.OrdinalIgnoreCase)
            || propertyName.Equals("outputSchema", StringComparison.OrdinalIgnoreCase)
            || propertyName.Equals("arguments", StringComparison.OrdinalIgnoreCase);

    private static string EventName(StudioAiChatEventType type) => type switch
    {
        StudioAiChatEventType.MessageStart => "message_start",
        StudioAiChatEventType.TextDelta => "text_delta",
        StudioAiChatEventType.ToolCallStart => "tool_call_start",
        StudioAiChatEventType.ToolCallDelta => "tool_call_delta",
        StudioAiChatEventType.ToolCallStop => "tool_call_stop",
        StudioAiChatEventType.MessageStop => "message_stop",
        StudioAiChatEventType.Error => "error",
        StudioAiChatEventType.TranscriptProvenance => "transcript_provenance",
        _ => "message"
    };

    internal readonly record struct StudioAiSseStreamOptions(
        TimeSpan KeepaliveInterval,
        CancellationToken CancellationToken);

    internal static async Task StreamSseEventsWithKeepaliveAsync(
        HttpResponse response,
        IAsyncEnumerable<StudioAiChatEvent> events,
        StudioAiSseStreamOptions options)
    {
        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken);
        await using var enumerator = events.GetAsyncEnumerator(streamCts.Token);
        using var heartbeat = new PeriodicTimer(options.KeepaliveInterval);
        var state = new SsePumpState
        {
            Response = response,
            Enumerator = enumerator,
            Heartbeat = heartbeat,
            StreamCts = streamCts,
        };
        await PumpSseStreamAsync(state).ConfigureAwait(false);
    }

    private static async Task PumpSseStreamAsync(SsePumpState state)
    {
        var token = state.StreamCts.Token;
        var nextEvent = state.Enumerator.MoveNextAsync().AsTask();
        var tick = state.Heartbeat.WaitForNextTickAsync(token).AsTask();
        try
        {
            while (true)
            {
                var completed = await Task.WhenAny(nextEvent, tick).ConfigureAwait(false);
                if (completed == tick && !await tick.ConfigureAwait(false))
                {
                    return;
                }

                if (completed == tick)
                {
                    await WriteSseKeepaliveAsync(state.Response, token).ConfigureAwait(false);
                    tick = state.Heartbeat.WaitForNextTickAsync(token).AsTask();
                    continue;
                }

                if (!await nextEvent.ConfigureAwait(false))
                {
                    return;
                }

                var evt = state.Enumerator.Current;
                await WriteSseEventAsync(state.Response, EventName(evt.Type), evt, token).ConfigureAwait(false);
                nextEvent = state.Enumerator.MoveNextAsync().AsTask();
            }
        }
        finally
        {
            await state.StreamCts.CancelAsync().ConfigureAwait(false);
            await ObservePendingTaskAsync(nextEvent).ConfigureAwait(false);
            await ObservePendingTaskAsync(tick).ConfigureAwait(false);
        }
    }

    private readonly struct SsePumpState
    {
        public required HttpResponse Response { get; init; }
        public required IAsyncEnumerator<StudioAiChatEvent> Enumerator { get; init; }
        public required PeriodicTimer Heartbeat { get; init; }
        public required CancellationTokenSource StreamCts { get; init; }
    }

    private static async Task ObservePendingTaskAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Ignore cancellation or secondary faults while tearing down the SSE stream.
        }
    }

    private static async Task WriteSseKeepaliveAsync(HttpResponse response, CancellationToken cancellationToken)
    {
        await response.WriteAsync(": keepalive\n\n", cancellationToken).ConfigureAwait(false);
        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteSseEventAsync(
        HttpResponse response,
        string eventName,
        StudioAiChatEvent value,
        CancellationToken cancellationToken)
    {
        await response.WriteAsync("event: ", cancellationToken).ConfigureAwait(false);
        await response.WriteAsync(eventName, cancellationToken).ConfigureAwait(false);
        await response.WriteAsync("\n", cancellationToken).ConfigureAwait(false);
        await response.WriteAsync("data: ", cancellationToken).ConfigureAwait(false);
        await JsonSerializer
            .SerializeAsync(response.Body, value, Honua.Ai.StudioAiProxy.StudioAiProxyJsonContext.Default.StudioAiChatEvent, cancellationToken)
            .ConfigureAwait(false);
        await response.WriteAsync("\n\n", cancellationToken).ConfigureAwait(false);
        await response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Task<string?> RecordAuditAsync(
        HttpContext context,
        (IAuditLog AuditLog, StudioAiProxyCallSummary Summary, DateTimeOffset StartedAt) audit,
        CancellationToken cancellationToken)
    {
        var details = new StudioAiProxyAuditDetails
        {
            Kind = audit.Summary.Kind,
            Model = audit.Summary.Model,
            PromptTokens = audit.Summary.PromptTokens,
            CompletionTokens = audit.Summary.CompletionTokens,
            LatencyMs = audit.Summary.LatencyMs,
            StopReason = audit.Summary.StopReason?.ToString(),
            ErrorMessage = audit.Summary.ErrorMessage
        };

        var (actor, actorType) = AuditContextResolver.ResolveCanonicalActor(context);
        var auditEvent = new AuditEvent
        {
            Timestamp = audit.StartedAt,
            EventType = AuditEventType.AdminAction,
            Actor = actor,
            ActorType = actorType,
            ResourceType = "studio_ai_provider",
            ResourceId = string.IsNullOrEmpty(audit.Summary.Provider) ? null : audit.Summary.Provider,
            Action = "studio_ai.chat",
            Outcome = audit.Summary.Succeeded ? AuditOutcome.Success : AuditOutcome.Failure,
            CorrelationId = AuditContextResolver.ResolveCorrelationId(context),
            RemoteIp = AuditContextResolver.ResolveRemoteIp(context),
            UserAgent = AuditContextResolver.ResolveUserAgent(context),
            Details = JsonSerializer.Serialize(
                details,
                Honua.Ai.StudioAiProxy.StudioAiProxyJsonContext.Default.StudioAiProxyAuditDetails)
        };

        return audit.AuditLog.RecordAsync(auditEvent, cancellationToken);
    }

    private static IResult BadRequest(HttpContext context, string detail, string code)
        => ProblemDetailsHelpers.CreateProblem(
            context,
            "https://honua.io/problems/admin",
            StatusCodes.Status400BadRequest,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
            detail,
            code);

    private static void SetNoStore(HttpContext context)
        => context.Response.Headers.CacheControl = "no-store";
}
