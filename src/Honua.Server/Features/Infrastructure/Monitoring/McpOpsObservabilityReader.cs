// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class McpOpsObservabilityReader(
    IOpsHealthSnapshotService healthSnapshots,
    IOpsFindingsEvidenceSource findings,
    IOperateEventFeed operateEvents,
    IAuthorizationService authorization,
    IServiceProvider services) : IMcpOpsObservabilityReader
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;

    private readonly IOpsHealthSnapshotService _healthSnapshots = healthSnapshots;
    private readonly IOpsFindingsEvidenceSource _findings = findings;
    private readonly IOperateEventFeed _operateEvents = operateEvents;
    private readonly IAuthorizationService _authorization = authorization;
    private readonly IServiceProvider _services = services;

    public async Task<JsonElement> GetOpsHealthAsync(
        ClaimsPrincipal principal,
        CancellationToken cancellationToken)
    {
        await EnsureOpsReadAsync(principal, cancellationToken).ConfigureAwait(false);

        var snapshot = await _healthSnapshots.GetAsync(cancellationToken).ConfigureAwait(false);
        return Serialize(snapshot, OpsObservabilityJsonContext.Default.OpsHealthSnapshotResponse);
    }

    public async Task<JsonElement> GetOpsFindingsAsync(
        ClaimsPrincipal principal,
        McpOpsFindingsArgument argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argument);
        await EnsureOpsReadAsync(principal, cancellationToken).ConfigureAwait(false);

        var severity = McpOpsReaderHelpers.ParseOptionalEnum<OpsFindingSeverity>(argument.Severity, "severity");
        var open = await _findings.ListOpenAsync(_services.GetService<IOpsFindingEpisodeReader>(), cancellationToken)
            .ConfigureAwait(false);
        var filtered = open.Findings.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(argument.FindingId))
        {
            filtered = filtered.Where(f => string.Equals(
                f.Id,
                argument.FindingId.Trim(),
                StringComparison.Ordinal));
        }

        if (severity is not null)
        {
            var severityName = severity.Value.ToString();
            filtered = filtered.Where(f => string.Equals(f.Severity, severityName, StringComparison.Ordinal));
        }

        if (!string.IsNullOrWhiteSpace(argument.Rule))
        {
            filtered = filtered.Where(f => string.Equals(
                f.Rule,
                argument.Rule.Trim(),
                StringComparison.OrdinalIgnoreCase));
        }

        var response = new OpsFindingsListResponse
        {
            // REST and MCP project the same open findings list; neither adapter invents values.
            GeneratedAt = open.GeneratedAt,
            EvidencePosture = open.EvidencePosture,
            Findings = filtered.ToArray(),
        };

        return Serialize(response, OpsObservabilityJsonContext.Default.OpsFindingsListResponse);
    }

    public async Task<JsonElement> ListAlertEventsAsync(
        ClaimsPrincipal principal,
        McpAlertEventsArgument argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argument);
        await EnsureOpsReadAsync(principal, cancellationToken).ConfigureAwait(false);
        EnsureAlertAdminIsolation(principal);

        var query = _services.GetService<IAlertEventQuery>()
            ?? throw new GeoprocessingPreconditionFailedException(
                "The alert-event query surface is unavailable in this composition.");

        var (ruleId, ruleName) = ParseAlertRule(argument.Rule);
        var filter = new AlertEventFilter
        {
            From = argument.From,
            To = argument.To,
            RuleId = ruleId,
            RuleName = ruleName,
            Source = ParseAlertSource(argument.Source),
            Severities = OptionalList(McpOpsReaderHelpers.ParseOptionalEnum<AlertSeverity>(argument.Severity, "severity")),
            LifecycleStatuses = OptionalList(McpOpsReaderHelpers.ParseOptionalEnum<AlertLifecycleStatus>(
                argument.LifecycleState,
                "lifecycleState")),
            PageSize = ClampPageSize(argument.PageSize),
            Cursor = Clean(argument.Cursor)
        };

        var page = await query.ListAsync(filter, cancellationToken).ConfigureAwait(false);
        var items = page.Items.Select(ObservabilityAlertEventResponseMapper.Map).ToArray();

        var response = new ObservabilityAlertEventPageResponse
        {
            Items = items,
            NextCursor = page.NextCursor,
            EvidencePosture = BuildEventPosture(EvidencePostureVocabulary.SourceIds.AlertEvents, "alert-event-store", argument.From, argument.To, items.Select(item => item.OccurredAt), page.NextCursor is not null, partial: false),
        };

        return Serialize(response, ObservabilityJsonContext.Default.ObservabilityAlertEventPageResponse);
    }

    public async Task<JsonElement> ListOperateEventsAsync(
        ClaimsPrincipal principal,
        McpOperateEventsArgument argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argument);
        await EnsureAdminReadAsync(principal, cancellationToken).ConfigureAwait(false);

        var filter = BuildOperateEventFilter(argument);
        var page = await _operateEvents.ListAsync(filter, cancellationToken).ConfigureAwait(false);
        var response = new OperateEventPageResponse
        {
            Items = page.Items.Select(OperateEventResponseMapper.Map).ToArray(),
            PartialResult = page.PartialResult,
            NextCursor = page.NextCursor,
            SourceErrors = page.SourceErrors?.ToDictionary(
                pair => pair.Key.ToString().ToLowerInvariant(),
                pair => pair.Value),
            EvidencePosture = BuildEventPosture(
                EvidencePostureVocabulary.SourceIds.OperateEvents,
                "operate-event-feed",
                argument.From,
                argument.To,
                page.Items.Select(item => item.OccurredAt),
                page.Truncated || page.NextCursor is not null,
                page.PartialResult),
        };

        return Serialize(response, ObservabilityJsonContext.Default.OperateEventPageResponse);
    }

    private static OperateEventFilter BuildOperateEventFilter(McpOperateEventsArgument argument)
    {
        var cursor = Clean(argument.Cursor);
        if (!OperateEventCursor.IsValid(cursor))
        {
            throw new GeoprocessingValidationException("'cursor' is invalid.");
        }

        return new OperateEventFilter
        {
            From = argument.From,
            To = argument.To,
            Kinds = ParseOperateKinds(argument.Kind),
            CorrelationId = Clean(argument.CorrelationId),
            OperationId = Clean(argument.OperationId),
            ReleaseId = Clean(argument.ReleaseId),
            PageSize = ClampPageSize(argument.PageSize),
            Cursor = cursor,
        };
    }

    public async Task<JsonElement> ListOpsEventsAsync(
        ClaimsPrincipal principal,
        McpOpsEventsArgument argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(argument);
        await EnsureOpsReadAsync(principal, cancellationToken).ConfigureAwait(false);

        var response = await _services.GetRequiredService<OpsStoredEventReader>().ListAsync(
            new OpsStoredEventFilter
            {
                From = argument.From,
                To = argument.To,
                Kind = argument.Kind,
                Cursor = argument.Cursor,
                PageSize = argument.PageSize,
            },
            cancellationToken).ConfigureAwait(false);
        return Serialize(response, OpsObservabilityJsonContext.Default.OpsStoredEventListResponse);
    }

    private async Task EnsureOpsReadAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        await EnsurePolicyAuthorizedAsync(
            principal,
            AuthenticationExtensions.OpsReadPolicy,
            "Caller is not authorized to read operational observability.",
            cancellationToken).ConfigureAwait(false);
        EnsurePlatformAdminAuthority(principal);
    }

    private async Task EnsureAdminReadAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        await EnsurePolicyAuthorizedAsync(
            principal,
            AuthenticationExtensions.AdminPolicy,
            "Caller is not authorized to read operate events.",
            cancellationToken).ConfigureAwait(false);
        EnsurePlatformAdminAuthority(principal);
    }

    private async Task EnsurePolicyAuthorizedAsync(
        ClaimsPrincipal principal,
        string policyName,
        string denialMessage,
        CancellationToken cancellationToken)
    {
        var resource = new DefaultHttpContext
        {
            User = principal,
            RequestAborted = cancellationToken
        };
        resource.Request.Method = HttpMethods.Get;

        var result = await _authorization
            .AuthorizeAsync(principal, resource, policyName)
            .ConfigureAwait(false);

        if (result is null || !result.Succeeded)
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: denialMessage);
        }
    }

    private void EnsurePlatformAdminAuthority(ClaimsPrincipal principal)
    {
        if (!PlatformDeployAuthority.IsAuthorized(principal, _services.GetService<IOptions<TenantContextOptions>>()?.Value))
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: PlatformDeployAuthority.DenialMessage,
                policyCode: PlatformDeployAuthority.DenialCode);
        }
    }

    private void EnsureAlertAdminIsolation(ClaimsPrincipal principal)
    {
        var tenant = _services.GetService<ITenantContext>();
        var options = _services.GetService<IOptions<TenantContextOptions>>()?.Value ?? new TenantContextOptions();
        var httpContext = _services.GetService<IHttpContextAccessor>()?.HttpContext;
        if (tenant?.Source is TenantContextSource.Claim or TenantContextSource.Header ||
            httpContext?.Request.Headers.ContainsKey(TenantContextOptions.TenantHeaderName) == true ||
            options.TenantClaimTypes.Any(type => principal.HasClaim(claim =>
                string.Equals(claim.Type, type, StringComparison.OrdinalIgnoreCase))))
        {
            throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: "Preview alert administration requires an instance administrator without a tenant scope. Tenant-owned alerts are not implemented.");
        }
    }

    private static AlertEventSource? ParseAlertSource(string? source) => Clean(source)?.ToLowerInvariant() switch
    {
        null => null,
        "gis" => AlertEventSource.Gis,
        "ops" => AlertEventSource.Ops,
        _ => throw new GeoprocessingValidationException($"Unsupported source '{source}'. Expected 'gis' or 'ops'.")
    };

    private static List<OperateEventKind>? ParseOperateKinds(IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0)
        {
            return null;
        }

        var parsed = new List<OperateEventKind>(values.Count);
        for (var i = 0; i < values.Count; i++)
        {
            var value = values[i];
            if (string.IsNullOrWhiteSpace(value) ||
                !Enum.TryParse<OperateEventKind>(value, ignoreCase: true, out var kind) ||
                !Enum.IsDefined(kind))
            {
                throw new GeoprocessingValidationException(
                    $"Unsupported kind '{value}' at index {i}.");
            }

            parsed.Add(kind);
        }

        return parsed;
    }

    private static (long? RuleId, string? RuleName) ParseAlertRule(string? rule)
    {
        var cleaned = Clean(rule);
        if (cleaned is null)
        {
            return (null, null);
        }

        return long.TryParse(cleaned, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ruleId)
            ? (ruleId, null)
            : (null, cleaned);
    }

    private static IReadOnlyList<TEnum>? OptionalList<TEnum>(TEnum? value)
        where TEnum : struct, Enum =>
        value is null ? null : [value.Value];

    private static int ClampPageSize(int? pageSize) =>
        Math.Min(MaxPageSize, Math.Max(1, pageSize ?? DefaultPageSize));

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static EvidencePosture BuildEventPosture(
        string sourceId, string backendId, DateTimeOffset? requestedFrom, DateTimeOffset? requestedTo,
        IEnumerable<DateTimeOffset> observations, bool hasMore, bool partial)
    {
        var generatedAt = DateTimeOffset.UtcNow;
        var values = observations.OrderBy(value => value).ToArray();

        var coverage = new EvidenceSourceCoverage
        {
            RequestedFrom = requestedFrom,
            RequestedTo = requestedTo,
            ReturnedFrom = values.Length == 0 ? null : values[0],
            ReturnedTo = values.Length == 0 ? null : values[^1],
            HasMore = hasMore,
            Truncated = hasMore,
        };

        var source = partial
            ? EvidencePostureFactory.Partial(
                sourceId,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                backendId,
                generatedAt,
                EventWindowValidity,
                EvidencePostureVocabulary.ReasonCodes.PartialResult,
                coverage)
            : EvidencePostureFactory.Complete(
                sourceId,
                EvidencePostureVocabulary.BackendKinds.DurableStore,
                backendId,
                generatedAt,
                EventWindowValidity,
                coverage);

        return EvidencePostureFactory.Build(generatedAt, source);
    }

    private static readonly TimeSpan EventWindowValidity = TimeSpan.FromMinutes(5);

    private static JsonElement Serialize<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var json = JsonSerializer.Serialize(value, typeInfo);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
