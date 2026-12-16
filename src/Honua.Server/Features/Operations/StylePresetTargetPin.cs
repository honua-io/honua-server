// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Styling.Domain;

namespace Honua.Server.Features.Operations;

internal sealed record StylePresetTargetPin
{
    internal const string PublicationIdKey = "expectedPublicationId";
    internal const string ResourceIdKey = "expectedResourceId";
    internal const string StorageBindingIdKey = "expectedStorageBindingId";
    internal const string StorageLayerIdKey = "expectedStorageLayerId";
    internal const string BeforeStyleFingerprintKey = "expectedBeforeStyleFingerprint";
    internal const string AfterStyleFingerprintKey = "expectedAfterStyleFingerprint";
    internal const string BeforeLayerStyleVersionKey = "expectedBeforeLayerStyleVersion";
    internal const string BeforeStyleSummaryKey = "beforeStyleSummary";
    internal const string AfterStyleSummaryKey = "afterStyleSummary";
    internal const string ApplyModeSummaryKey = "styleApplyMode";

    private static readonly string[] RequiredPinKeys =
    [
        PublicationIdKey,
        ResourceIdKey,
        StorageBindingIdKey,
        StorageLayerIdKey,
        BeforeStyleFingerprintKey,
        AfterStyleFingerprintKey,
    ];

    private static readonly string[] AllPinKeys =
    [
        .. RequiredPinKeys,
        BeforeLayerStyleVersionKey,
    ];

    public required string PublicationId { get; init; }
    public required string ResourceId { get; init; }
    public required string StorageBindingId { get; init; }
    public required int StorageLayerId { get; init; }
    public string? BeforeStyleFingerprint { get; init; }
    public string? AfterStyleFingerprint { get; init; }
    public int? BeforeLayerStyleVersion { get; init; }
    public string? BeforeStyleSummary { get; init; }
    public string? AfterStyleSummary { get; init; }
    public string? ApplyModeSummary { get; init; }

    public Dictionary<string, string?> Parameters()
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [PublicationIdKey] = PublicationId,
            [ResourceIdKey] = ResourceId,
            [StorageBindingIdKey] = StorageBindingId,
            [StorageLayerIdKey] = StorageLayerId.ToString(CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrWhiteSpace(BeforeStyleFingerprint))
        {
            values[BeforeStyleFingerprintKey] = BeforeStyleFingerprint;
        }
        if (!string.IsNullOrWhiteSpace(AfterStyleFingerprint))
        {
            values[AfterStyleFingerprintKey] = AfterStyleFingerprint;
        }
        if (BeforeLayerStyleVersion is { } version)
        {
            values[BeforeLayerStyleVersionKey] = version.ToString(CultureInfo.InvariantCulture);
        }

        return values;
    }

    public OperationRequest ApplyTo(OperationRequest request)
    {
        var parameters = new Dictionary<string, string?>(request.Parameters, StringComparer.Ordinal);
        parameters.Remove(BeforeLayerStyleVersionKey);
        parameters.Remove(BeforeStyleSummaryKey);
        parameters.Remove(AfterStyleSummaryKey);
        parameters.Remove(ApplyModeSummaryKey);

        foreach (var (key, value) in Parameters())
        {
            parameters[key] = value;
        }
        SetIfPresent(parameters, BeforeStyleSummaryKey, BeforeStyleSummary);
        SetIfPresent(parameters, AfterStyleSummaryKey, AfterStyleSummary);
        SetIfPresent(parameters, ApplyModeSummaryKey, ApplyModeSummary);
        return request with { Parameters = parameters };
    }

    public static bool HasPin(OperationRequest request) => AllPinKeys.Any(request.Parameters.ContainsKey);

    public static void RequirePin(OperationRequest request)
    {
        foreach (var key in RequiredPinKeys)
        {
            if (!request.Parameters.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException("The style preset request is missing its approved target identity.", nameof(request));
            }
        }
    }

    public void VerifyRequired(OperationRequest request)
    {
        RequirePin(request);
        if (string.IsNullOrWhiteSpace(BeforeStyleFingerprint) || string.IsNullOrWhiteSpace(AfterStyleFingerprint))
        {
            throw new ArgumentException(StylePresetProposalTargetChanged.ProposalReason, nameof(request));
        }

        foreach (var (key, value) in Parameters())
        {
            if (!request.Parameters.TryGetValue(key, out var actual) || !string.Equals(actual, value, StringComparison.Ordinal))
            {
                throw new ArgumentException(StylePresetProposalTargetChanged.ProposalReason, nameof(request));
            }
        }

        if (request.Parameters.TryGetValue(BeforeLayerStyleVersionKey, out var pinnedVersion)
            && !string.IsNullOrWhiteSpace(pinnedVersion)
            && !string.Equals(pinnedVersion, BeforeLayerStyleVersion?.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            throw new ArgumentException(StylePresetProposalTargetChanged.ProposalReason, nameof(request));
        }
    }

    public void VerifyIfPresent(OperationRequest request)
    {
        if (HasPin(request))
        {
            VerifyRequired(request);
        }
    }

    private static void SetIfPresent(Dictionary<string, string?> parameters, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            parameters[key] = value;
        }
    }
}
