// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;

namespace Honua.Server.Features.Operations;

internal sealed class StylePresetApprovalMapper : IOperationApprovalRequestMapper
{
    public string OperationId => StylePresetOperation.OperationId;

    public OperationGatewayRequest Map(OperationApprovalRequestContext input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (descriptor, request, context, decision) = (input.Descriptor, input.Request, input.Context, input.Decision);
        if (descriptor.OperationId != OperationId || request.OperationId != OperationId)
        {
            throw new ArgumentException("The mapper only accepts style.apply-preset requests.", nameof(input));
        }
        StylePresetTargetPin.RequirePin(request);
        var payload = new StylePresetApprovalPayload
        {
            Parameters = new Dictionary<string, string?>(request.Parameters, StringComparer.Ordinal),
            DryRun = request.DryRun,
            TenantId = context.TenantId,
            SchemaName = context.SchemaName,
        };
        var serialized = JsonSerializer.Serialize(payload, StylePresetApprovalJsonContext.Default.StylePresetApprovalPayload);
        return new OperationGatewayRequest
        {
            OperationInstanceId = context.OperationInstanceId,
            OperationId = OperationId,
            Kind = OperationClass.AdminConfigChange,
            RequestedBy = context.PrincipalId,
            Reason = decision.Reason,
            CorrelationId = context.CorrelationId,
            ExecutionPayload = serialized,
            Plan = new OperationProposalPlan
            {
                Summary = $"{(payload.DryRun ? "Preview" : "Apply")} style '{payload.Parameters["styleId"]}' "
                    + $"on service '{payload.Parameters["serviceId"]}', layer '{payload.Parameters["serviceLayerIndex"]}'.",
                Diff = BuildDiff(payload.Parameters),
                RiskLevel = ProposalRiskLevel.Medium,
                ExecutionPayload = serialized,
            },
        };
    }

    private static string[] BuildDiff(Dictionary<string, string?> parameters)
    {
        var lines = new List<string>(4)
        {
            $"target: service '{parameters["serviceId"]}', layer {parameters["serviceLayerIndex"]} "
                + $"(publication '{parameters[StylePresetTargetPin.PublicationIdKey]}', storage layer {parameters[StylePresetTargetPin.StorageLayerIdKey]})",
            $"before: {ReadDisplayValue(parameters, StylePresetTargetPin.BeforeStyleSummaryKey, parameters[StylePresetTargetPin.BeforeStyleFingerprintKey]!)}",
            $"after: {ReadDisplayValue(parameters, StylePresetTargetPin.AfterStyleSummaryKey, $"style '{parameters["styleId"]}'")}",
        };
        if (parameters.TryGetValue(StylePresetTargetPin.ApplyModeSummaryKey, out var applyMode)
            && !string.IsNullOrWhiteSpace(applyMode))
        {
            lines.Add($"action: {applyMode}");
        }

        return [.. lines];
    }

    private static string ReadDisplayValue(Dictionary<string, string?> parameters, string key, string fallback)
        => parameters.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : fallback;

    public OperationApprovalReplayMapping MapReplay(OperationGatewayRequest request)
    {
        var payload = JsonSerializer.Deserialize(request.Plan?.ExecutionPayload ?? request.ExecutionPayload
            ?? throw new InvalidOperationException("The style preset replay payload is unavailable."),
            StylePresetApprovalJsonContext.Default.StylePresetApprovalPayload)
            ?? throw new InvalidOperationException("The style preset replay payload is invalid.");
        var replay = new OperationRequest { OperationId = OperationId, Parameters = payload.Parameters, DryRun = payload.DryRun };
        StylePresetTargetPin.RequirePin(replay);
        return new OperationApprovalReplayMapping
        {
            Request = replay,
            TenantId = payload.TenantId,
            SchemaName = payload.SchemaName,
        };
    }
}

internal sealed record StylePresetApprovalPayload
{
    public Dictionary<string, string?> Parameters { get; init; } = new(StringComparer.Ordinal);
    public bool DryRun { get; init; }
    public string? TenantId { get; init; }
    public string? SchemaName { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StylePresetApprovalPayload))]
internal sealed partial class StylePresetApprovalJsonContext : JsonSerializerContext;
