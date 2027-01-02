// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Exceptions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Monitoring;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Features.Admin;

internal static class OpsObservabilityEndpoints
{
    public static void MapOpsObservabilityEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // Read-only ops-reader authorization (A12): the GET reads (ops-health, findings) additionally
        // admit an ops:read credential, while the mutating POST (findings/propose) still requires full
        // admin write — the ops-read policy is method-aware, so applying it at the group keeps every
        // mutation admin-only.
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/observability")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Observability")
            .RequireOpsReadAuthorization()
            .RequirePlatformAdminAuthority();

        group.MapOpsIncidentEndpoints();

        group.MapGet("/ops-health", HandleGetOpsHealth)
            .WithDisplayName("Get Ops Health Snapshot")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<OpsHealthSnapshotResponse>();

        group.MapGet("/ops-health/history", HandleGetOpsHealthHistory)
            .WithDisplayName("Get Ops Health History")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<OpsHealthHistoryResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapGet("/findings", HandleGetFindings)
            .WithDisplayName("Get Ops Findings")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<OpsFindingsListResponse>();

        group.MapGet("/ops-events", HandleListOpsEvents)
            .WithDisplayName("List Stored Operations Events")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<OpsStoredEventListResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/findings/{findingId}/propose", HandleProposeFinding)
            .WithDisplayName("Propose Ops Finding Action")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .Produces<OpsFindingProposeResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPost("/findings/{findingId}/acknowledge", HandleAcknowledgeFinding)
            .WithDisplayName("Acknowledge Ops Finding")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Post }))
            .Produces<OpsFindingAcknowledgeResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/autonomy/policies", (Delegate)HandleListAutonomyPolicies)
            .WithDisplayName("List Ops Autonomy Policies")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<OpsAutonomyPolicyListResponse>()
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/autonomy/policies/{rule}", HandleGetAutonomyPolicy)
            .WithDisplayName("Get Ops Autonomy Policy")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<OpsAutonomyPolicyResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPut("/autonomy/policies/{rule}", HandleSetAutonomyPolicy)
            .WithDisplayName("Set Ops Autonomy Policy")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Put }))
            .Produces<OpsAutonomyPolicyResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/autonomy/settings", (Delegate)HandleGetAutonomySettings)
            .WithDisplayName("Get Ops Autonomy Settings")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<OpsAutonomySettingsResponse>()
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPut("/autonomy/settings", HandleSetAutonomySettings)
            .WithDisplayName("Set Ops Autonomy Settings")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Put }))
            .Produces<OpsAutonomySettingsResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> HandleGetOpsHealth(
        [FromServices] IOpsHealthSnapshotService service,
        HttpContext context)
    {
        var snapshot = await service.GetAsync(context.RequestAborted).ConfigureAwait(false);
        return Results.Json(snapshot, OpsObservabilityJsonContext.Default.OpsHealthSnapshotResponse);
    }

    private static async Task<IResult> HandleGetOpsHealthHistory(
        [FromServices] OpsHealthHistoryService service,
        HttpContext context,
        string? window = null,
        string? resolution = null,
        bool perReplica = false)
    {
        if (!OpsHealthHistoryQuery.TryParse(window, resolution, perReplica, out var error, out var query))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                error ?? "Invalid history query.");
        }

        var response = await service.GetAsync(query, context.RequestAborted).ConfigureAwait(false);
        return Results.Json(response, OpsObservabilityJsonContext.Default.OpsHealthHistoryResponse);
    }

    private static async Task<IResult> HandleGetFindings(
        [FromServices] IOpsFindingsEvidenceSource service,
        HttpContext context)
    {
        var response = await service.ListOpenAsync(
            context.RequestServices.GetService<IOpsFindingEpisodeReader>(), context.RequestAborted).ConfigureAwait(false);
        return Results.Json(response, OpsObservabilityJsonContext.Default.OpsFindingsListResponse);
    }

    private static async Task<IResult> HandleListOpsEvents(
        [FromServices] OpsStoredEventReader reader,
        HttpContext context,
        [AsParameters] OpsStoredEventFilter filter)
    {
        try
        {
            var response = await reader.ListAsync(filter, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(response, OpsObservabilityJsonContext.Default.OpsStoredEventListResponse);
        }
        catch (GeoprocessingValidationException exception)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest, ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest), exception.Message);
        }
        catch (GeoprocessingPreconditionFailedException exception)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status503ServiceUnavailable, ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable), exception.Message);
        }
    }

    // Acknowledging stops the reminders for the finding's current episode on every node; a new episode or a
    // higher severity reminds again. The admin audit trail records who acknowledged it.
    private static async Task<IResult> HandleAcknowledgeFinding(
        string findingId,
        [FromServices] IOpsFindingsEvidenceSource service,
        HttpContext context)
    {
        if (context.RequestServices.GetService<PostgresOpsNotificationStore>() is not { } schedules)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status503ServiceUnavailable,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                "Acknowledgements need the PostgreSQL control-plane store, which this server is not using.");
        }

        var evaluation = await service.EvaluateWithEvidenceAsync(context.RequestAborted).ConfigureAwait(false);
        var finding = evaluation.Findings.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, findingId, StringComparison.Ordinal) && candidate.Severity >= OpsFindingSeverity.Warning);
        if (finding is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status404NotFound,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                $"Finding '{findingId}' is not open at Warning or Critical, so there is nothing to acknowledge.");
        }

        var actor = AuditContextResolver.ResolveActor(context, out _);
        var now = evaluation.EvaluatedAt;
        await schedules.ObserveAsync(new("finding", finding.Id, finding.Severity), now, context.RequestAborted)
            .ConfigureAwait(false);
        await schedules.AcknowledgeFindingAsync(new(finding.Id, actor, now), context.RequestAborted).ConfigureAwait(false);
        return Results.Json(
            new OpsFindingAcknowledgeResponse { FindingId = finding.Id, AcknowledgedAt = now, AcknowledgedBy = actor },
            OpsObservabilityJsonContext.Default.OpsFindingAcknowledgeResponse);
    }

    private static async Task<IResult> HandleProposeFinding(
        string findingId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] OpsFindingProposeRequest? request,
        [FromServices] IOpsFindingsService service,
        HttpContext context)
    {
        OpsFindingProposalResult result;
        try
        {
            var root = RootProvisioningOperationIds.Normalize(request?.RootProvisioningOperationId);
            result = await service.ProposeAsync(findingId, root, context.RequestAborted).ConfigureAwait(false);
        }
        catch (ArgumentException ex) when (ex is not ArgumentNullException)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status400BadRequest,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
                ex.Message);
        }
        catch (ResourceConflictException ex)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status409Conflict,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status409Conflict),
                ex.Message);
        }

        if (result.Status is OpsFindingProposalStatus.FindingNotFound or OpsFindingProposalStatus.NoRecommendedAction)
        {
            var detail = result.Status == OpsFindingProposalStatus.FindingNotFound
                ? $"Finding '{findingId}' was not found or its underlying condition has cleared."
                : $"Finding '{findingId}' has no recommended action to propose.";
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status404NotFound,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                detail);
        }

        if (result.Status is OpsFindingProposalStatus.GatewayUnavailable)
        {
            // The server is running without its durable control-plane backend, so the approval
            // gateway is not wired and the recommended fix cannot be routed. Surface a 503
            // so callers can distinguish "temporarily degraded" from a not-found/no-action finding.
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status503ServiceUnavailable,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
                result.Message
                    ?? "The control-plane operation gateway is unavailable; the recommended action cannot be proposed.");
        }

        return Results.Json(
            ToProposeResponse(result),
            OpsObservabilityJsonContext.Default.OpsFindingProposeResponse);
    }

    internal static OpsFindingProposeResponse ToProposeResponse(OpsFindingProposalResult result) => new()
    {
        FindingId = result.FindingId,
        Status = result.Status.ToString(),
        ProposalId = result.ProposalId,
        ExecutionOperationId = result.ExecutionOperationId,
        Message = result.Message,
        RootProvisioningOperationId = result.RootProvisioningOperationId,
    };

    private static async Task<IResult> HandleListAutonomyPolicies(
        [FromServices] IOptionsMonitor<OpsAutonomyOptions> options,
        [FromServices] IOpsFindingsService findingsService,
        HttpContext context)
    {
        var store = ResolveAutonomyStore(context);
        if (store is null)
        {
            return AutonomyStoreUnavailable();
        }

        var snapshots = await store.ListPoliciesAsync(context.RequestAborted).ConfigureAwait(false);
        var rules = await DiscoverAutonomyRulesAsync(
                snapshots,
                options.CurrentValue,
                findingsService,
                context.RequestAborted)
            .ConfigureAwait(false);
        var snapshotsByRule = snapshots.ToDictionary(item => item.Policy.Rule, StringComparer.Ordinal);
        var response = new OpsAutonomyPolicyListResponse
        {
            GeneratedAt = DateTimeOffset.UtcNow,
            Policies = rules.Select(rule =>
            {
                snapshotsByRule.TryGetValue(rule, out var storedSnapshot);
                var persisted = storedSnapshot is { IsPersisted: true }
                    ? storedSnapshot.Policy
                    : null;
                return MapPolicySnapshot(new OpsAutonomyPolicySnapshot
                {
                    Policy = OpsAutonomyPolicyDefaults.Resolve(rule, options.CurrentValue, persisted),
                    IsPersisted = persisted is not null,
                    TrackRecord = storedSnapshot?.TrackRecord ?? EmptyTrack(rule),
                });
            }).ToArray(),
        };

        return Results.Json(response, OpsObservabilityJsonContext.Default.OpsAutonomyPolicyListResponse);
    }

    private static async Task<IResult> HandleGetAutonomyPolicy(
        string rule,
        [FromServices] IOptionsMonitor<OpsAutonomyOptions> options,
        [FromServices] IOpsFindingsService findingsService,
        HttpContext context)
    {
        if (!TryValidateRule(rule, out var error))
        {
            return BadRequest(error);
        }

        var store = ResolveAutonomyStore(context);
        if (store is null)
        {
            return AutonomyStoreUnavailable();
        }

        var policy = await store.GetPolicyAsync(rule, context.RequestAborted).ConfigureAwait(false);
        var snapshots = await store.ListPoliciesAsync(context.RequestAborted).ConfigureAwait(false);
        var storedSnapshot = snapshots.FirstOrDefault(item => string.Equals(item.Policy.Rule, rule, StringComparison.Ordinal));
        var knownRules = await DiscoverAutonomyRulesAsync(
                snapshots,
                options.CurrentValue,
                findingsService,
                context.RequestAborted)
            .ConfigureAwait(false);
        if (policy is null && !knownRules.Contains(rule, StringComparer.Ordinal))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(
                StatusCodes.Status404NotFound,
                ProblemDetailsHelpers.GetTitle(StatusCodes.Status404NotFound),
                $"Autonomy policy for rule '{rule}' was not found.");
        }

        var snapshot = new OpsAutonomyPolicySnapshot
        {
            Policy = OpsAutonomyPolicyDefaults.Resolve(rule, options.CurrentValue, policy),
            IsPersisted = policy is not null,
            TrackRecord = storedSnapshot?.TrackRecord ?? EmptyTrack(rule),
        };

        return Results.Json(MapPolicySnapshot(snapshot), OpsObservabilityJsonContext.Default.OpsAutonomyPolicyResponse);
    }

    private static async Task<IResult> HandleSetAutonomyPolicy(
        string rule,
        OpsAutonomyPolicyUpdateRequest? request,
        [FromServices] IOptionsMonitor<OpsAutonomyOptions> options,
        HttpContext context)
    {
        if (!TryValidateRule(rule, out var error))
        {
            return BadRequest(error);
        }

        if (request is null)
        {
            return BadRequest("A request body is required.");
        }

        if (!TryParseMode(request.Mode, out var mode, out error))
        {
            return BadRequest(error);
        }

        if (request.MaxAutoActionsPerWindow is <= 0)
        {
            return BadRequest("'maxAutoActionsPerWindow' must be greater than zero.");
        }

        if (request.WindowSeconds is <= 0)
        {
            return BadRequest("'windowSeconds' must be greater than zero.");
        }

        if (request.MaxBlastRadius is <= 0)
        {
            return BadRequest("'maxBlastRadius' must be greater than zero.");
        }

        var store = ResolveAutonomyStore(context);
        if (store is null)
        {
            return AutonomyStoreUnavailable();
        }

        var existing = OpsAutonomyPolicyDefaults.Resolve(
            rule,
            options.CurrentValue,
            await store.GetPolicyAsync(rule, context.RequestAborted).ConfigureAwait(false));
        var updated = existing with
        {
            Rule = rule,
            Mode = mode ?? existing.Mode,
            MaxAutoActionsPerWindow = request.MaxAutoActionsPerWindow ?? existing.MaxAutoActionsPerWindow,
            Window = TimeSpan.FromSeconds(request.WindowSeconds ?? (int)Math.Ceiling(existing.Window.TotalSeconds)),
            MaxBlastRadius = request.MaxBlastRadius ?? existing.MaxBlastRadius,
        };

        var snapshot = await store
            .SetPolicyAsync(updated, context.GetUserIdentity(), request.Reason, context.RequestAborted)
            .ConfigureAwait(false);

        return Results.Json(MapPolicySnapshot(snapshot), OpsObservabilityJsonContext.Default.OpsAutonomyPolicyResponse);
    }

    private static async Task<IResult> HandleGetAutonomySettings(HttpContext context)
    {
        var store = ResolveAutonomyStore(context);
        if (store is null)
        {
            return AutonomyStoreUnavailable();
        }

        var settings = await store.GetSettingsAsync(context.RequestAborted).ConfigureAwait(false);
        return Results.Json(MapSettings(settings), OpsObservabilityJsonContext.Default.OpsAutonomySettingsResponse);
    }

    private static async Task<IResult> HandleSetAutonomySettings(
        OpsAutonomySettingsUpdateRequest? request,
        HttpContext context)
    {
        if (request is null)
        {
            return BadRequest("A request body is required.");
        }

        if (!request.KillSwitchEnabled.HasValue)
        {
            return BadRequest("'killSwitchEnabled' is required.");
        }

        var store = ResolveAutonomyStore(context);
        if (store is null)
        {
            return AutonomyStoreUnavailable();
        }

        return await UpdateAutonomySettingsAsync(request, context, store).ConfigureAwait(false);
    }

    internal static async Task<IResult> UpdateAutonomySettingsAsync(
        OpsAutonomySettingsUpdateRequest request,
        HttpContext context,
        IOpsAutonomyPolicyStore store)
    {
        var change = BuildAutonomyChange(request, context);
        if (await EnforceConfigKillSwitchLockAsync(change, context).ConfigureAwait(false) is { } locked)
        {
            return locked;
        }

        var writer = context.RequestServices.GetService<OpsAutonomySettingsWriter>();
        try
        {
            var settings = writer is null
                ? await store.SetSettingsAsync(change.Settings, change.ChangedBy, change.Reason,
                    context.RequestAborted).ConfigureAwait(false)
                : await writer.SetAsync(change, context.RequestAborted).ConfigureAwait(false);
            return Results.Json(MapSettings(settings), OpsObservabilityJsonContext.Default.OpsAutonomySettingsResponse);
        }
        catch (OpsAutonomyKillSwitchLockedException exception)
        {
            return ConflictProblem(exception.Message);
        }
        catch (NpgsqlException exception) when (writer is null)
        {
            return ProblemDetailsHelpers.CreateAdminUnavailable(
                context,
                exception,
                "The durable control plane is unavailable; ops autonomy is inert and policy changes are read-only.");
        }
        catch (Exception exception) when (writer is not null
            && exception is IOException or TimeoutException or NpgsqlException)
        {
            return ProblemDetailsHelpers.CreateAdminUnavailable(
                context,
                exception,
                "The autonomy control update could not be completed. The stop may be partially applied; retry the requested setting.");
        }
    }

    private static async Task<IResult?> EnforceConfigKillSwitchLockAsync(
        OpsAutonomySettingsChange change,
        HttpContext context)
    {
        if (change.Settings.KillSwitchEnabled || !change.ConfigKillSwitchEnabled)
        {
            return null;
        }

        if (context.RequestServices.GetService<IOpsWatchdogKillSwitch>() is { } watchdog)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await watchdog.SuspendAsync(timeout.Token).ConfigureAwait(false);
        }

        return ConflictProblem(
            "The autonomy kill switch is locked on by deployment configuration and cannot be cleared via the API.");
    }

    private static IResult ConflictProblem(string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(
            StatusCodes.Status409Conflict,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status409Conflict),
            detail);

    private static OpsAutonomySettingsChange BuildAutonomyChange(
        OpsAutonomySettingsUpdateRequest request,
        HttpContext context) => new(
            new OpsAutonomySettings { KillSwitchEnabled = request.KillSwitchEnabled!.Value },
            context.GetUserIdentity(), request.Reason)
        {
            ConfigKillSwitchEnabled = context.RequestServices
                .GetService<IOptionsMonitor<OpsAutonomyOptions>>()?.CurrentValue.KillSwitchEnabled == true
        };

    private static IOpsAutonomyPolicyStore? ResolveAutonomyStore(HttpContext context)
        => context.RequestServices.GetService<IOpsAutonomyPolicyStore>();

    private static IResult AutonomyStoreUnavailable()
        => ProblemDetailsHelpers.CreateAdminProblem(
            StatusCodes.Status503ServiceUnavailable,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status503ServiceUnavailable),
            "The durable control plane is unavailable; ops autonomy is inert and policy changes are read-only.");

    private static IResult BadRequest(string detail)
        => ProblemDetailsHelpers.CreateAdminProblem(
            StatusCodes.Status400BadRequest,
            ProblemDetailsHelpers.GetTitle(StatusCodes.Status400BadRequest),
            detail);

    private static bool TryValidateRule(string? rule, out string error)
    {
        if (string.IsNullOrWhiteSpace(rule))
        {
            error = "Rule is required.";
            return false;
        }

        if (rule.Length > 128)
        {
            error = "Rule must not exceed 128 characters.";
            return false;
        }

        if (rule.Any(static ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == '.')))
        {
            error = "Rule may contain only letters, numbers, hyphen, underscore, or dot.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool TryParseMode(string? raw, out OpsAutonomyMode? mode, out string error)
    {
        mode = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = string.Empty;
            return true;
        }

        if (Enum.TryParse<OpsAutonomyMode>(raw, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
        {
            mode = parsed;
            error = string.Empty;
            return true;
        }

        error = "'mode' must be ProposeOnly or AutoApply.";
        return false;
    }

    private static async Task<IReadOnlyList<string>> DiscoverAutonomyRulesAsync(
        IReadOnlyList<OpsAutonomyPolicySnapshot> snapshots,
        OpsAutonomyOptions options,
        IOpsFindingsService findingsService,
        CancellationToken cancellationToken)
    {
        var rules = new HashSet<string>(StringComparer.Ordinal);
        rules.UnionWith(snapshots
            .Select(snapshot => snapshot.Policy.Rule)
            .Where(OpsAutonomyPolicyDefaults.IsValidRule));

        rules.UnionWith(options.Rules.Keys.Where(OpsAutonomyPolicyDefaults.IsValidRule));

        rules.UnionWith(OpsAutonomyPolicyDefaults.BuiltInKnownRules);
        var activeFindings = await findingsService.EvaluateAsync(cancellationToken).ConfigureAwait(false);
        rules.UnionWith(activeFindings
            .Where(finding => OpsAutonomyPolicyDefaults.IsValidRule(finding.Rule))
            .Select(finding => finding.Rule));

        return rules.OrderBy(static rule => rule, StringComparer.Ordinal).ToArray();
    }

    private static OpsAutonomyPolicyResponse MapPolicySnapshot(OpsAutonomyPolicySnapshot snapshot)
        => new()
        {
            Rule = snapshot.Policy.Rule,
            IsPersisted = snapshot.IsPersisted,
            Mode = snapshot.Policy.Mode.ToString(),
            MaxAutoActionsPerWindow = snapshot.Policy.MaxAutoActionsPerWindow,
            WindowSeconds = (int)Math.Ceiling(snapshot.Policy.Window.TotalSeconds),
            MaxBlastRadius = snapshot.Policy.MaxBlastRadius,
            UpdatedAt = snapshot.Policy.UpdatedAt,
            UpdatedBy = snapshot.Policy.UpdatedBy,
            TrackRecord = MapTrack(snapshot.TrackRecord),
        };

    private static OpsAutonomySettingsResponse MapSettings(OpsAutonomySettings settings)
        => new()
        {
            KillSwitchEnabled = settings.KillSwitchEnabled,
            UpdatedAt = settings.UpdatedAt,
            UpdatedBy = settings.UpdatedBy,
        };

    private static OpsAutonomyTrackRecordResponse MapTrack(OpsAutonomyTrackRecord track)
        => new()
        {
            ProposalsRaised = track.ProposalsRaised,
            ProposalsApproved = track.ProposalsApproved,
            ProposalsRejected = track.ProposalsRejected,
            AutoApplied = track.AutoApplied,
            RolledBack = track.RolledBack,
            Failed = track.Failed,
            FirstActivityAt = track.FirstActivityAt,
            LastActivityAt = track.LastActivityAt,
        };

    private static OpsAutonomyTrackRecord EmptyTrack(string rule)
        => new()
        {
            Rule = rule,
        };
}
