// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Realtime;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Security;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Honua.Ai.Protocols.Mcp;

internal static class McpEndpointExtensions
{
    public const string RoutePath = "/mcp";

    private const string JsonMimeType = "application/json";
    private const string EventStreamMimeType = "text/event-stream";

    private const int NotificationAcceptedStatusCode = StatusCodes.Status202Accepted;

    internal static readonly JsonElement JsonNullId = CreateJsonNullElement();

    public static IEndpointRouteBuilder MapMcpDataAccessSurface(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var mcpOptions = endpoints.ServiceProvider.GetService<IOptions<McpOptions>>()?.Value;
        if (mcpOptions is { Enabled: false })
        {
            return endpoints;
        }

        endpoints.MapMcpProtectedResourceMetadata();

        endpoints.MapPost(RoutePath,
                static (HttpContext context, CancellationToken ct) => HandlePostAsync(context, ct))
            .AddEndpointFilter(ProtectedResourceChallengeFilter)
            .AddEndpointFilter(McpModernHttp.ValidateOriginAsync)
            .AddEndpointFilter(McpBearerAuthenticationEndpointExtensions.AuthenticateBearerAsync)
            .AddEndpointFilter(McpBearerAuthenticationEndpointExtensions.RequireDiscoveryAuthenticationAsync)
            .AddEndpointFilter(McpAgentCredentialAdmission.RequireAgentCredentialAsync)
            .WithDisplayName("MCP Operator Surface")
            .WithName("McpDataAccessSurface")
            .WithMetadata(HandlerAuthorizedEndpointMetadata.Instance)
            .WithSummary("MCP JSON-RPC dispatcher for planning, execution, lifecycle, and results.")
            .WithDescription("Accepts JSON-RPC 2.0 requests over the Streamable-HTTP transport. Supports stateless 2026-07-28 requests with per-request metadata and mirrored headers, including server/discover. Legacy initialize negotiates 2025-06-18 or 2025-03-26 sessions. Responds with application/json or, when the client accepts text/event-stream, a single SSE message frame. Modern requests are single messages. Legacy batches support: notifications/initialized, tools/list, tools/call, resources/list, resources/templates/list, resources/read, prompts/list, and prompts/get.")
            .WithTags("Mcp")
            .WithRouteAgentRule("Enforces central MCP tool side-effect and human-approval gating at dispatch.");

        endpoints.MapGet(RoutePath,
                static (HttpContext context, CancellationToken ct) => HandleGetAsync(context, ct))
            .AddEndpointFilter(ProtectedResourceChallengeFilter)
            .AddEndpointFilter(McpModernHttp.ValidateOriginAsync)
            .AddEndpointFilter(McpBearerAuthenticationEndpointExtensions.AuthenticateBearerAsync)
            .AddEndpointFilter(McpBearerAuthenticationEndpointExtensions.RequireDiscoveryAuthenticationAsync)
            .AddEndpointFilter(McpAgentCredentialAdmission.RequireAgentCredentialAsync)
            .WithDisplayName("MCP Operator Surface (SSE stream)")
            .WithName("McpDataAccessSurfaceStream")
            .WithMetadata(LongLivedStreamEndpointMetadata.Instance)
            .WithSummary("Opens the legacy MCP server-to-client Server-Sent-Events stream.")
            .WithDescription("Legacy Streamable-HTTP GET endpoint. Opens a text/event-stream for notifications with a valid Mcp-Session-Id. The modern transport uses POST.")
            .WithTags("Mcp");

        endpoints.MapDelete(RoutePath,
                static (HttpContext context, CancellationToken ct) => HandleDeleteAsync(context, ct))
            .AddEndpointFilter(ProtectedResourceChallengeFilter)
            .AddEndpointFilter(McpModernHttp.ValidateOriginAsync)
            .AddEndpointFilter(McpBearerAuthenticationEndpointExtensions.AuthenticateBearerAsync)
            .AddEndpointFilter(McpBearerAuthenticationEndpointExtensions.RequireDiscoveryAuthenticationAsync)
            .AddEndpointFilter(McpAgentCredentialAdmission.RequireAgentCredentialAsync)
            .WithDisplayName("MCP Operator Surface (session termination)")
            .WithName("McpDataAccessSurfaceTerminate")
            .WithSummary("Terminates a legacy MCP session.")
            .WithDescription("Legacy Streamable-HTTP DELETE endpoint. Removes the session identified by the Mcp-Session-Id header. The modern transport uses POST.")
            .WithTags("Mcp")
            .WithRouteAgentRule("Terminates only the caller's own MCP session.");

        return endpoints;
    }

    private static ValueTask<object?> ProtectedResourceChallengeFilter(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        McpProtectedResourceMetadataEndpointExtensions.StampChallengeOnUnauthorized(context.HttpContext);
        return next(context);
    }

    internal static string TokenReplayContinuationId(string sessionId) => $"mcp-session:{sessionId}";

    private static Task<bool> BindTokenReplayContinuationAsync(HttpContext context, string sessionId) =>
        OidcAuthenticationExtensions.TryBindTokenReplayContinuationAsync(context, TokenReplayContinuationId(sessionId));

    internal static async Task HandlePostAsync(HttpContext context, CancellationToken cancellationToken)
    {
        // One platform budget covers body reading and the entire batch, not a fresh
        // budget per tool. Keep an explicitly supplied cancellation token as well.
        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context));
        cancellationToken = requestCancellation.Token;
        cancellationToken.ThrowIfCancellationRequested();

        if (await McpModernHttp.TryRejectPostPreconditionsAsync(context, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var surface = context.RequestServices.GetRequiredService<McpDataAccessSurface>();
        var sessions = context.RequestServices.GetRequiredService<McpSessionManager>();
        var logger = context.RequestServices.GetRequiredService<ILogger<McpDataAccessSurface>>();
        var options = context.RequestServices.GetRequiredService<IOptions<McpOptions>>().Value;

        // Bound the body before parsing so an oversized request is refused
        // without buffering it whole.
        var maxBodyBytes = ResolveMaxRequestBodyBytes(options);
        var body = await ReadBoundedBodyAsync(context.Request, maxBodyBytes, cancellationToken).ConfigureAwait(false);
        if (body is null)
        {
            McpLog.RequestBodyTooLarge(logger, maxBodyBytes);
            await WriteSingleAsync(
                context,
                ErrorResponse(
                    JsonNullId,
                    McpErrorMapper.InvalidRequest(
                        $"Request body exceeds the {maxBodyBytes.ToString(CultureInfo.InvariantCulture)}-byte limit for this endpoint.")),
                cancellationToken,
                StatusCodes.Status413PayloadTooLarge).ConfigureAwait(false);
            return;
        }

        JsonDocument? document;
        try
        {
            document = JsonDocument.Parse(body.Value);
        }
        catch (JsonException ex)
        {
            McpLog.RequestParseFailed(logger, ex.Message);
            await WriteParseErrorAsync(context, ex, cancellationToken).ConfigureAwait(false);
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            if (McpModernProtocol.AppliesTo(context, root))
            {
                await McpModernHttp.HandlePostAsync(context, root, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (context.Features.Get<TokenReplayAdmissionFeature>() is { Scope.CanBindContinuation: false })
            {
                await McpBearerAuthenticationEndpointExtensions.BuildInvalidTokenResult().ExecuteAsync(context)
                    .ConfigureAwait(false);
                return;
            }

            var isInitialize = IsInitialize(root);
            var principalKey = McpAuthorizationHelper.ResolveSessionBindingKey(context);
            if (principalKey is null)
            {
                McpLog.SessionRejected(logger, "durable-actor-required");
                await WriteSingleAsync(
                    context,
                    ErrorResponse(JsonNullId, McpErrorMapper.SessionActorRequired()),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            // Streamable-HTTP session enforcement: when the client presents an
            // Mcp-Session-Id it MUST be one this server issued, otherwise the
            // spec requires HTTP 404 so the client knows to re-initialize. The
            // initialize request itself never carries a (validated) session id —
            // it is how a session is established — so it bypasses validation.
            // A live session is additionally bound to the principal that
            // established it (A3 binding): a different identity presenting
            // the id is rejected with a structured auth error rather than allowed
            // to ride the session.
            if (!isInitialize
                && context.Request.Headers.TryGetValue(McpSessionManager.SessionHeaderName, out var presented)
                && !string.IsNullOrEmpty(presented.ToString()))
            {
                var validation = await sessions.ValidateAccessAsync(presented.ToString(), principalKey, cancellationToken).ConfigureAwait(false);
                switch (validation)
                {
                    case McpSessionValidation.Unknown:
                        {
                            // The id is unknown to this instance AND to the shared
                            // session store when one is composed, so no instance can
                            // honour the session it names. The spec answer is 404 so
                            // the client re-initializes; serving it session-less would
                            // silently drop the negotiated state (workflow view,
                            // elicitation) and change what tools/list returns mid-
                            // session. The stateless fallback is
                            // kept only as an explicit development convenience: when
                            // enabled, strip the header so downstream session
                            // consumers observe the request as session-less, and do
                            // not echo a session id.
                            if (options.StatelessSessionFallback
                                && IsWellFormedSessionId(presented.ToString()))
                            {
                                McpLog.SessionServedStateless(logger, SessionIdPrefix(presented.ToString()));
                                context.Request.Headers.Remove(McpSessionManager.SessionHeaderName);
                                break;
                            }

                            McpLog.SessionRejected(logger, "unknown-or-expired");
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            return;
                        }

                    case McpSessionValidation.PrincipalMismatch:
                        McpLog.SessionRejected(logger, "principal-mismatch");
                        await WriteSingleAsync(
                            context,
                            ErrorResponse(ResponseIdForEarlyError(root), McpErrorMapper.SessionPrincipalMismatch()),
                            cancellationToken).ConfigureAwait(false);
                        return;
                }

                if (validation == McpSessionValidation.Valid)
                {
                    await BindTokenReplayContinuationAsync(context, presented.ToString()).ConfigureAwait(false);
                }
            }

            // Rehydrate the session-negotiated workflow view onto
            // the request so tools/list observes the same bounded surface for the
            // life of the session. Read after session validation and only from a
            // session this principal is bound to, so a view can never ride a session
            // belonging to another identity. A stateless-fallback request (the
            // header was stripped above) simply observes no session view.
            HydrateSessionWorkflowView(context, sessions);

            if (root.ValueKind == JsonValueKind.Array)
            {
                await HandleBatchAsync(context, surface, root, options, logger, principalKey, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteSingleAsync(
                    context,
                    ErrorResponse(
                        JsonNullId,
                        McpErrorMapper.InvalidRequest(
                            "Request body must be a JSON-RPC 2.0 request object or batch array.")),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            var response = await ProcessMessageAsync(context, surface, root, principalKey, cancellationToken).ConfigureAwait(false);
            if (response is null)
            {
                context.Response.StatusCode = NotificationAcceptedStatusCode;
                return;
            }

            // A successful initialize establishes a session bound to the calling
            // principal (anonymous where the endpoint allows it). Issue the id on
            // the Mcp-Session-Id response header so the client echoes it on every
            // subsequent request. Under the per-principal quota the registry evicts
            // that principal's own least-recently-used session, or refuses in
            // reject mode. Global pressure evicts anonymous sessions only and never
            // another principal. A refusal is a retryable structured error instead
            // of a session header (A3 hardening).
            if (isInitialize && response.Error is null)
            {
                // Bind the client's advertised elicitation
                // capability (recorded on HttpContext.Items during initialize) to
                // the session so clarification-emitting tools can later choose the
                // MCP-native elicitation projection over the proprietary envelope.
                var elicitationSupported =
                    context.Items.TryGetValue(McpDataAccessSurface.ElicitationCapabilityItemKey, out var flag)
                    && flag is true;

                // Bind the workflow discovery view the client
                // negotiated at initialize (recorded on HttpContext.Items during
                // initialize) to the session, so later tools/list calls on this
                // session receive the same bounded surface without repeating the
                // selector. Discovery only — it grants no authority.
                var negotiatedView =
                    context.Items.TryGetValue(Views.McpWorkflowViewNegotiation.HttpContextItemKey, out var view)
                        ? view as string
                        : null;
                var sessionId = await sessions.TryCreateSessionAsync(
                    principalKey, elicitationSupported, negotiatedView, cancellationToken).ConfigureAwait(false);
                if (sessionId is not null)
                {
                    context.Response.Headers[McpSessionManager.SessionHeaderName] = sessionId;
                    await BindTokenReplayContinuationAsync(context, sessionId).ConfigureAwait(false);
                    McpLog.SessionIssued(logger, sessionId);
                }
                else
                {
                    McpLog.SessionRejected(logger, "capacity-reached");
                    context.Response.Headers["Retry-After"] =
                        options.SessionCapacityRetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                    context.Response.Headers["Honua-Retryable"] = "true";
                    response = ErrorResponse(
                        response.Id ?? JsonNullId,
                        McpErrorMapper.SessionCapacityReached(
                            options.SessionCapacityRetryAfterSeconds,
                            context.TraceIdentifier));
                }
            }

            await WriteSingleAsync(context, response, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async Task HandleGetAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (await McpModernHttp.TryRejectSessionVerbAsync(context).ConfigureAwait(false))
        {
            return;
        }

        var sessions = context.RequestServices.GetRequiredService<McpSessionManager>();
        var logger = context.RequestServices.GetRequiredService<ILogger<McpDataAccessSurface>>();
        var options = context.RequestServices.GetRequiredService<IOptions<McpOptions>>().Value;

        // Per the Streamable-HTTP spec the standalone GET stream is optional: a
        // server that does not offer server-initiated messages MUST answer 405
        // (+ Allow) so the client skips it. This is the default posture:
        // it keeps spec-compliant SDK clients — which open this stream
        // unconditionally after initialize — from hanging it at a non-streaming
        // ingress (CloudFront → API Gateway → Lambda) and, critically, from
        // treating the stream's teardown as a signal that the session is gone.
        if (!options.ServerInitiatedStreamEnabled)
        {
            RejectGetMethodNotAllowed(context);
            return;
        }

        if (!AcceptsEventStream(context))
        {
            // The transport reserves GET for the SSE channel; a client that does
            // not accept text/event-stream cannot use it.
            RejectGetMethodNotAllowed(context);
            return;
        }

        var sessionId = context.Request.Headers[McpSessionManager.SessionHeaderName].ToString();
        var principalKey = McpAuthorizationHelper.ResolveSessionBindingKey(context);
        if (principalKey is null)
        {
            McpLog.SessionRejected(logger, "durable-actor-required");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var validation = string.IsNullOrEmpty(sessionId)
            ? McpSessionValidation.Unknown
            : await sessions.ValidateAccessAsync(sessionId, principalKey, cancellationToken).ConfigureAwait(false);
        if (validation == McpSessionValidation.PrincipalMismatch)
        {
            // A live session bound to another identity: refuse the stream rather
            // than leak server-push traffic across principals.
            McpLog.SessionRejected(logger, "principal-mismatch");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (validation != McpSessionValidation.Valid || !sessions.TryGetReader(sessionId, out var reader))
        {
            McpLog.SessionRejected(logger, "stream-requires-valid-session");
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await OpenNotificationStreamAsync(context, sessionId, reader, cancellationToken).ConfigureAwait(false);
    }

    private static async Task OpenNotificationStreamAsync(HttpContext context, string sessionId,
        System.Threading.Channels.ChannelReader<string> reader, CancellationToken cancellationToken)
    {
        var sessions = context.RequestServices.GetRequiredService<McpSessionManager>();
        if (!McpRealtimeStream.TryParsePosition(context.Request.Headers["Last-Event-ID"].ToString(), out var after))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var provider = McpRealtimeStream.ResolveFanout(context.RequestServices);
        await using var streamLease = provider is null
            ? null
            : await provider.TryAcquireMcpStreamAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (provider is not null && (streamLease is null || !streamLease.IsHeld))
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        var head = provider is null
            ? 0
            : (await provider.GetWindowAsync(RealtimeFamily.Mcp, cancellationToken).ConfigureAwait(false)).Head;
        await using var subscription = provider is null
            ? null
            : new RealtimeStreamSubscription(provider, sessionId, after ?? head, streamLease!);
        using var watch = sessions.AcquireSessionWatch(sessionId);
        await BindTokenReplayContinuationAsync(context, sessionId).ConfigureAwait(false);
        StartEventStream(context);
        // Flush the response head so the client (and proxies) see the open SSE
        // stream immediately, before the first server-initiated frame is available.
        await context.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);

        // Close the stream when the client disconnects OR the session is terminated
        // (DELETE /mcp completes the channel, which ends the drain loop below).
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, sessions.GetLifetimeToken(sessionId), streamLease?.LostToken ?? CancellationToken.None);
        try
        {
            if (subscription is null)
            {
                await PumpSessionStreamAsync(context.Response.Body, reader, linked.Token).ConfigureAwait(false);
            }
            else
            {
                await McpRealtimeStream.PumpAsync(context.Response.Body, reader, subscription, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Client disconnected or session terminated — normal stream teardown.
            // Critically, this handler NEVER terminates the session on stream
            // closure: session lifetime is bounded only by DELETE /mcp or
            // the idle TTL, so a client whose GET stream is severed by a
            // non-streaming ingress can keep POSTing on the same session id.
        }
    }

    internal static async Task PumpSessionStreamAsync(
        Stream output,
        System.Threading.Channels.ChannelReader<string> reader,
        CancellationToken cancellationToken)
    {
        await foreach (var payload in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            await WriteEventToStreamAsync(output, payload, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task HandleDeleteAsync(HttpContext context, CancellationToken cancellationToken)
    {
        if (await McpModernHttp.TryRejectSessionVerbAsync(context).ConfigureAwait(false))
        {
            return;
        }

        var sessions = context.RequestServices.GetRequiredService<McpSessionManager>();
        var logger = context.RequestServices.GetRequiredService<ILogger<McpDataAccessSurface>>();

        var sessionId = context.Request.Headers[McpSessionManager.SessionHeaderName].ToString();
        if (string.IsNullOrEmpty(sessionId))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var principalKey = McpAuthorizationHelper.ResolveSessionBindingKey(context);
        if (principalKey is null)
        {
            McpLog.SessionRejected(logger, "durable-actor-required");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        switch (await sessions.ValidateAccessAsync(sessionId, principalKey, cancellationToken).ConfigureAwait(false))
        {
            case McpSessionValidation.PrincipalMismatch:
                McpLog.SessionRejected(logger, "principal-mismatch");
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;

            case McpSessionValidation.Unknown:
                McpLog.SessionTerminated(logger, sessionId, found: false);
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
        }

        await TerminateSessionAsync(context, sessionId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task TerminateSessionAsync(HttpContext context, string sessionId, CancellationToken cancellationToken)
    {
        var sessions = context.RequestServices.GetRequiredService<McpSessionManager>();
        var logger = context.RequestServices.GetRequiredService<ILogger<McpDataAccessSurface>>();
        var termination = await sessions.TerminateAsync(sessionId, cancellationToken).ConfigureAwait(false);
        McpLog.SessionTerminated(logger, sessionId, termination == McpSessionTermination.Terminated);
        if (termination == McpSessionTermination.NotRevocable)
        {
            context.Response.Headers[HeaderNames.Allow] = "GET, POST";
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        context.Response.StatusCode = termination switch
        {
            McpSessionTermination.Terminated => StatusCodes.Status204NoContent,
            McpSessionTermination.StoreUnavailable => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status404NotFound
        };
    }

    private static void RejectGetMethodNotAllowed(HttpContext context)
    {
        context.Response.Headers[HeaderNames.Allow] = "POST, DELETE";
        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
    }

    internal static async Task<ReadOnlyMemory<byte>?> ReadBoundedBodyAsync(
        HttpRequest request,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength is { } declared && declared > maxBytes)
        {
            return null;
        }

        var initialCapacity = BoundedBodyInitialCapacity(maxBytes);
        byte[] bytes;
        int length;
        using (var buffer = new MemoryStream(initialCapacity))
        {
            var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                int read;
                while ((read = await request.Body.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > maxBytes)
                    {
                        return null;
                    }

                    buffer.Write(chunk, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }

            bytes = buffer.GetBuffer();
            length = (int)buffer.Length;
        }

        var body = new ReadOnlyMemory<byte>(bytes, 0, length);
        return body.Span.StartsWith(Utf8ByteOrderMark) ? body[Utf8ByteOrderMark.Length..] : body;
    }

    internal static int BoundedBodyInitialCapacity(long maxBytes)
    {
        const int smallCapacity = 16 * 1024;
        if (maxBytes <= 0)
        {
            return 0;
        }

        return (int)Math.Min(smallCapacity, maxBytes);
    }

    private static ReadOnlySpan<byte> Utf8ByteOrderMark => [0xEF, 0xBB, 0xBF];

    private static long ResolveMaxRequestBodyBytes(McpOptions options) =>
        Math.Clamp(options.MaxRequestBodyBytes, 1, Array.MaxLength);

    private static async Task HandleBatchAsync(
        HttpContext context,
        McpDataAccessSurface surface,
        JsonElement batch,
        McpOptions options,
        ILogger logger,
        string principalKey,
        CancellationToken cancellationToken)
    {
        // JSON-RPC 2.0 §6 specifies that an empty array is itself an invalid
        // request and must be answered with a single error response.
        if (batch.GetArrayLength() == 0)
        {
            await WriteSingleAsync(
                context,
                ErrorResponse(JsonNullId, McpErrorMapper.InvalidRequest("Batch must contain at least one request.")),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // Bound the batch before dispatching any element, so one request
        // cannot fan out into an unbounded run of serial dispatches. The batch as a
        // whole is refused, so no element's id is echoed.
        var maxBatchSize = Math.Max(1, options.MaxBatchSize);
        if (string.Equals(principalKey, McpSessionManager.AnonymousPrincipalKey, StringComparison.Ordinal))
        {
            maxBatchSize = Math.Min(maxBatchSize, Math.Max(1, options.MaxAnonymousBatchSize));
        }

        var batchLength = batch.GetArrayLength();
        if (batchLength > maxBatchSize)
        {
            McpLog.BatchTooLarge(logger, batchLength, maxBatchSize);
            await WriteSingleAsync(
                context,
                ErrorResponse(
                    JsonNullId,
                    McpErrorMapper.InvalidRequest(
                        $"Batch must contain at most {maxBatchSize.ToString(CultureInfo.InvariantCulture)} requests.")),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // MCP 2025-03-26 lifecycle: the `initialize` request MUST NOT be part
        // of a JSON-RPC batch because the server cannot negotiate a protocol
        // version mid-batch. Reject the entire batch with a single
        // invalid_request envelope whose id is null — the batch as a whole is
        // malformed, so echoing any individual element's id would be
        // misleading.
        if (BatchContainsInitialize(batch))
        {
            await WriteSingleAsync(
                context,
                ErrorResponse(
                    JsonNullId,
                    McpErrorMapper.InvalidRequest(
                        "The initialize request MUST NOT be part of a JSON-RPC batch per MCP 2025-03-26.")),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var responses = new List<McpJsonRpcResponse>();
        foreach (var element in batch.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (element.ValueKind != JsonValueKind.Object)
            {
                responses.Add(ErrorResponse(
                    JsonNullId,
                    McpErrorMapper.InvalidRequest("Batch element must be a JSON-RPC request object.")));
                continue;
            }

            var response = await ProcessMessageAsync(context, surface, element, principalKey, cancellationToken).ConfigureAwait(false);
            if (response is not null)
            {
                responses.Add(response);
            }
        }

        // All elements were notifications → transport-level 202 Accepted with no body.
        if (responses.Count == 0)
        {
            context.Response.StatusCode = NotificationAcceptedStatusCode;
            return;
        }

        await WriteBatchAsync(context, responses, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<McpJsonRpcResponse?> ProcessMessageAsync(
        HttpContext context,
        McpDataAccessSurface surface,
        JsonElement message,
        string principalKey,
        CancellationToken cancellationToken)
    {
        var idState = ClassifyRequestId(message);
        if (idState.Kind == RequestIdKind.Invalid)
        {
            // MCP 2025-03-26 / JSON-RPC 2.0: id must be a string or integer when
            // present. Null, boolean, fractional number, array, and object ids
            // are rejected — the server responds with id: null because it cannot
            // safely echo a value the client chose incorrectly.
            return ErrorResponse(
                JsonNullId,
                McpErrorMapper.InvalidRequest(
                    "Request id must be a string or integer when present (null, boolean, fractional, array, and object ids are not allowed)."));
        }

        McpJsonRpcRequest? request;
        try
        {
            request = message.Deserialize(McpJsonContext.Default.McpJsonRpcRequest);
        }
        catch (JsonException ex)
        {
            // A malformed envelope (for example, wrong field types) is never a
            // valid MCP notification. Returning HTTP 202 with no body would
            // mask the client-side bug; JSON-RPC 2.0 allows id: null on error
            // responses when the server cannot determine the client's id, so
            // surface invalid_request regardless of whether the broken message
            // carried an id field.
            LogJsonParseError(context, ex);
            return ErrorResponse(
                idState.Element ?? JsonNullId,
                McpErrorMapper.InvalidRequest("Request envelope is not a valid JSON-RPC message."));
        }

        if (request is null)
        {
            return ErrorResponse(
                idState.Element ?? JsonNullId,
                McpErrorMapper.InvalidRequest("Request envelope could not be deserialized."));
        }

        // Normalize request.Id so the dispatcher treats absent/notification the
        // same way regardless of how JsonElement? surfaced missing fields.
        request.Id = idState.Kind == RequestIdKind.Notification ? null : idState.Element;

        if (context.Items.ContainsKey(McpModernProtocol.RequestItemKey))
        {
            return await surface.DispatchAsync(context, request, cancellationToken).ConfigureAwait(false);
        }

        var sessions = context.RequestServices.GetRequiredService<McpSessionManager>();
        var sessionId = context.Request.Headers[McpSessionManager.SessionHeaderName].ToString();
        if (request.Id is null || request.Method is null
            || request.Method.StartsWith("notifications/", StringComparison.Ordinal)
            || request.Method == "initialize" || request.JsonRpc != "2.0")
        {
            var notificationResponse = await surface.DispatchAsync(context, request, cancellationToken).ConfigureAwait(false);
            if (notificationResponse is null && request.Method == "notifications/cancelled"
                && request.Params is { ValueKind: JsonValueKind.Object } parameters
                && parameters.TryGetProperty("requestId", out var targetId))
            {
                // Invalid cancellation parameters and unknown ids have no effect;
                // notifications never produce JSON-RPC responses or create work.
                await TryCancelRequestAsync(context, sessions, (sessionId, principalKey, targetId), cancellationToken)
                    .ConfigureAwait(false);
            }

            return notificationResponse;
        }

        McpSessionManager.McpRequestLease? lease;
        try
        {
            var admission = await sessions.StartRequestAsync(sessionId, principalKey, request.Id.Value, cancellationToken).ConfigureAwait(false);
            lease = admission.Lease;
            if (admission.State != McpRequestState.Active)
            {
                return ErrorResponse(request.Id.Value, MapAdmissionRejection(admission.State));
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsRequestStoreFailure(ex))
        {
            LogSessionStoreUnavailable(context, "request-register", ex);
            return ErrorResponse(request.Id.Value, McpErrorMapper.RequestRegistryUnavailable());
        }

        await using (lease)
        {
            try
            {
                var response = await surface.DispatchAsync(context, request, lease?.Token ?? cancellationToken).ConfigureAwait(false);
                if (lease is not null && !await lease.CompleteAsync().ConfigureAwait(false))
                {
                    return ErrorResponse(request.Id.Value, McpErrorMapper.RequestCancelled());
                }

                return response;
            }
            catch (OperationCanceledException) when (lease is not null && lease.Token.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested)
            {
                return ErrorResponse(request.Id.Value, McpErrorMapper.RequestCancelled());
            }
        }
    }

    private static Task WriteParseErrorAsync(HttpContext context, JsonException exception, CancellationToken cancellationToken)
    {
        LogJsonParseError(context, exception);
        var status = StatusCodes.Status200OK;
        if (McpModernProtocol.HasModernHeader(context.Request))
        {
            context.Items[McpModernProtocol.RequestItemKey] = true;
            status = StatusCodes.Status400BadRequest;
        }

        return WriteSingleAsync(context,
            ErrorResponse(JsonNullId, McpErrorMapper.ParseError("Request body is not valid JSON.")),
            cancellationToken, status);
    }

    private static void LogJsonParseError(HttpContext context, JsonException exception)
    {
        var logger = context.RequestServices?.GetService<ILoggerFactory>()
            ?.CreateLogger("Honua.Ai.Protocols.Mcp.McpEndpointExtensions");
        if (logger is not null)
        {
            McpLog.RequestParseFailed(logger, exception.Message);
        }
    }

    private static bool IsRequestStoreFailure(Exception exception)
        => exception is System.Data.Common.DbException
            or TimeoutException
            or OperationCanceledException
            or JsonException
            or ObjectDisposedException;

    private static McpJsonRpcError MapAdmissionRejection(McpRequestState state) => state switch
    {
        McpRequestState.Duplicate => McpErrorMapper.InvalidRequest("A request with this id is already active in this session."),
        McpRequestState.Capacity => McpErrorMapper.RequestCapacityReached(),
        _ => McpErrorMapper.SessionEnded(),
    };

    private static async Task TryCancelRequestAsync(
        HttpContext context,
        McpSessionManager sessions,
        (string SessionId, string PrincipalKey, JsonElement TargetId) target,
        CancellationToken cancellationToken)
    {
        try
        {
            await sessions.CancelRequestAsync(target.SessionId, target.PrincipalKey, target.TargetId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsRequestStoreFailure(ex))
        {
            LogSessionStoreUnavailable(context, "request-cancel", ex);
        }
    }

    private static void LogSessionStoreUnavailable(HttpContext context, string operation, Exception exception)
    {
        var logger = context.RequestServices?.GetService<ILoggerFactory>()
            ?.CreateLogger("Honua.Ai.Protocols.Mcp.McpEndpointExtensions");
        if (logger is not null)
        {
            McpLog.SessionStoreUnavailable(logger, operation, exception);
        }
    }

    private static void RecordServerErrorIfPresent(HttpContext context, McpJsonRpcResponse response)
    {
        if (McpErrorMapper.ResolveServerErrorStatusCode(response) is { } serverStatus)
        {
            ServedOutcome.RecordError(context, serverStatus, serverStatus);
        }
    }

    private static void RecordBatchServerErrorIfPresent(HttpContext context, List<McpJsonRpcResponse> responses)
    {
        int? recorded = null;
        foreach (var response in responses)
        {
            if (McpErrorMapper.ResolveServerErrorStatusCode(response) is not { } status)
            {
                continue;
            }

            if (recorded is null || status == StatusCodes.Status500InternalServerError)
            {
                recorded = status;
            }
        }

        if (recorded is { } serverStatus)
        {
            ServedOutcome.RecordError(context, serverStatus, serverStatus);
        }
    }

    internal static async Task WriteSingleAsync(
        HttpContext context,
        McpJsonRpcResponse response,
        CancellationToken cancellationToken,
        int statusCode = StatusCodes.Status200OK)
    {
        context.Response.StatusCode = statusCode;
        RecordServerErrorIfPresent(context, response);
        McpRetryableHeaders.Apply(context, response);

        if (AcceptsEventStream(context) && !context.Items.ContainsKey(McpModernProtocol.RequestItemKey))
        {
            // Streamable-HTTP: when the client accepts text/event-stream the
            // server MAY answer a POST with an SSE stream. We emit the single
            // JSON-RPC response as one `message` event and close the stream.
            var payload = JsonSerializer.Serialize(response, McpJsonContext.Default.McpJsonRpcResponse);
            StartEventStream(context);
            await WriteEventAsync(context, payload, cancellationToken).ConfigureAwait(false);
            return;
        }

        context.Response.ContentType = JsonMimeType;
        await JsonSerializer
            .SerializeAsync(context.Response.Body, response, McpJsonContext.Default.McpJsonRpcResponse, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task WriteBatchAsync(
        HttpContext context,
        List<McpJsonRpcResponse> responses,
        CancellationToken cancellationToken)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        RecordBatchServerErrorIfPresent(context, responses);

        if (AcceptsEventStream(context) && !context.Items.ContainsKey(McpModernProtocol.RequestItemKey))
        {
            var payload = JsonSerializer.Serialize(responses, McpJsonContext.Default.ListMcpJsonRpcResponse);
            StartEventStream(context);
            await WriteEventAsync(context, payload, cancellationToken).ConfigureAwait(false);
            return;
        }

        context.Response.ContentType = JsonMimeType;
        await JsonSerializer
            .SerializeAsync(
                context.Response.Body,
                responses,
                McpJsonContext.Default.ListMcpJsonRpcResponse,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool AcceptsEventStream(HttpContext context)
    {
        var accept = context.Request.Headers.Accept;
        if (accept.Count == 0)
        {
            return false;
        }

        foreach (var value in accept)
        {
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            // Strip any q-value/parameters after ';' and trim whitespace.
            if (value.Split(',')
                .Select(media => media.Split(';', 2)[0].Trim())
                .Any(token => token.Equals(EventStreamMimeType, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static void StartEventStream(HttpContext context)
    {
        context.Response.ContentType = EventStreamMimeType;
        // SSE responses must not be cached or buffered along the path.
        context.Response.Headers[HeaderNames.CacheControl] = "no-store, no-transform";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        context.Response.Headers[HeaderNames.Connection] = "keep-alive";
    }

    private static Task WriteEventAsync(HttpContext context, string json, CancellationToken cancellationToken) =>
        WriteEventToStreamAsync(context.Response.Body, json, cancellationToken);

    private static async Task WriteEventToStreamAsync(Stream output, string json, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        builder.Append("event: message\n");
        // A JSON payload never contains a raw newline at the top level after
        // serialization, so a single data: line is sufficient; the blank line
        // delimits the event per the SSE specification.
        builder.Append("data: ").Append(json).Append("\n\n");

        var bytes = Encoding.UTF8.GetBytes(builder.ToString());
        await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static McpJsonRpcResponse ErrorResponse(JsonElement id, McpJsonRpcError error) => new()
    {
        Id = id,
        Error = error
    };

    private static void HydrateSessionWorkflowView(HttpContext context, McpSessionManager sessions)
    {
        if (!context.Request.Headers.TryGetValue(McpSessionManager.SessionHeaderName, out var presented))
        {
            return;
        }

        var sessionId = presented.ToString();
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        var view = sessions.GetWorkflowView(sessionId);
        if (view is not null)
        {
            context.Items[Views.McpWorkflowViewNegotiation.HttpContextItemKey] = view;
        }
    }

    private const int MaxWellFormedSessionIdLength = 256;

    internal static bool IsWellFormedSessionId(string sessionId) =>
        sessionId.Length > 0
        && sessionId.Length <= MaxWellFormedSessionIdLength
        && sessionId.All(static c => c is >= '!' and <= '~');

    private static string SessionIdPrefix(string sessionId) =>
        sessionId.Length <= 8 ? sessionId : sessionId[..8];

    private static bool IsInitialize(JsonElement message) =>
        string.Equals(McpModernProtocol.ReadString(message, "method"), "initialize", StringComparison.Ordinal);

    private static bool BatchContainsInitialize(JsonElement batch)
        => batch.EnumerateArray().Any(IsInitialize);

    private static RequestIdState ClassifyRequestId(JsonElement message)
    {
        if (!message.TryGetProperty("id", out var idElement))
        {
            return new RequestIdState(RequestIdKind.Notification, null);
        }

        switch (idElement.ValueKind)
        {
            case JsonValueKind.String:
                return new RequestIdState(RequestIdKind.Valid, idElement.Clone());

            case JsonValueKind.Number:
                // MCP restricts numeric ids to integers to match the JSON-RPC 2.0
                // recommendation that ids not contain fractional parts. Validate
                // by token syntax so integers outside Int64 (which clients MAY
                // legally send per JSON's numeric model) are still accepted and
                // echoed back verbatim via the preserved JsonElement.
                return IsIntegerNumberToken(idElement)
                    ? new RequestIdState(RequestIdKind.Valid, idElement.Clone())
                    : new RequestIdState(RequestIdKind.Invalid, null);

            default:
                // Null, Boolean, Array, Object — all disallowed for request ids.
                return new RequestIdState(RequestIdKind.Invalid, null);
        }
    }

    internal static JsonElement ResponseIdForEarlyError(JsonElement message)
    {
        if (message.ValueKind == JsonValueKind.Object)
        {
            var idState = ClassifyRequestId(message);
            if (idState.Kind == RequestIdKind.Valid)
            {
                return idState.Element!.Value;
            }
        }

        return JsonNullId;
    }

    internal static bool IsIntegerNumberToken(JsonElement element)
    {
        var raw = element.GetRawText().AsSpan();
        if (raw.Length == 0)
        {
            return false;
        }

        var start = raw[0] == '-' ? 1 : 0;
        if (start >= raw.Length)
        {
            return false;
        }

        for (var i = start; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c == '.' || c == 'e' || c == 'E')
            {
                return false;
            }
        }

        return true;
    }

    private readonly record struct RequestIdState(RequestIdKind Kind, JsonElement? Element);

    private enum RequestIdKind
    {
        Notification,
        Valid,
        Invalid
    }

    private static JsonElement CreateJsonNullElement()
    {
        using var document = JsonDocument.Parse("null");
        return document.RootElement.Clone();
    }
}
