// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.RegularExpressions;

namespace Honua.Core.Features.Mcp.Provenance;

public static partial class McpProvenanceEnvelopeValidator
{
    private static readonly HashSet<string> AllowedGeoprocessingStatuses = new(StringComparer.Ordinal)
    {
        "succeeded",
        "failed",
        "cancelled",
    };

    public static IReadOnlyList<string> Validate(
        McpAnswerProvenanceEnvelope envelope,
        JsonElement? expectedResultPayload = null)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        var errors = new List<string>();
        if (!string.Equals(envelope.Schema, McpAnswerProvenanceConstants.Schema, StringComparison.Ordinal))
        {
            errors.Add($"schema must equal '{McpAnswerProvenanceConstants.Schema}'.");
        }

        ValidateCandidate(envelope, errors);
        ValidateLayers(envelope.Layers, errors);
        ValidateRequests(envelope.ExecutedRequests, errors);
        ValidateTopLevelDigestsAndIds(envelope, expectedResultPayload, errors);

        if (envelope.Geoprocessing is { } gp)
        {
            ValidateGeoprocessing(gp, errors);
        }

        return errors;
    }

    public static void EnsureValid(
        McpAnswerProvenanceEnvelope envelope,
        JsonElement? expectedResultPayload = null)
    {
        var errors = Validate(envelope, expectedResultPayload);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "Invalid MCP answer provenance envelope: " + string.Join("; ", errors));
        }
    }

    private static void ValidateCandidate(McpAnswerProvenanceEnvelope envelope, List<string> errors)
    {
        if (envelope.Candidate is null)
        {
            errors.Add("candidate is required.");
            return;
        }

        if (!Sha40Regex().IsMatch(envelope.Candidate.SourceSha ?? string.Empty))
        {
            errors.Add("candidate.source_sha must be a lowercase 40-char SHA.");
        }

        if (!Sha256DigestRegex().IsMatch(envelope.Candidate.ImageDigest ?? string.Empty))
        {
            errors.Add("candidate.image_digest must be a lowercase sha256 digest.");
        }

        if (envelope.Candidate.CandidateCutAt is { } cutAt && envelope.ExecutedAt < cutAt)
        {
            errors.Add("executed_at precedes candidate.candidate_cut_at.");
        }
    }

    private static void ValidateLayers(IReadOnlyList<McpProvenanceLayerReference>? layers, List<string> errors)
    {
        if (layers is not { Count: > 0 })
        {
            errors.Add("layers must be a non-empty array.");
            return;
        }

        var seen = new HashSet<(string LayerId, string Version)>();
        for (var i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            if (layer is null)
            {
                errors.Add($"layers[{i}] must be an object.");
                continue;
            }

            ValidateStringBounds(layer.LayerId, new StringBounds(1, 256, $"layers[{i}].layer_id"), errors);
            ValidateStringBounds(layer.Version, new StringBounds(1, 128, $"layers[{i}].version"), errors);
            if (layer.ResourceUri is not null)
            {
                ValidateStringBounds(layer.ResourceUri, new StringBounds(1, 512, $"layers[{i}].resource_uri"), errors);
            }

            if (layer.SourceRevision is not null)
            {
                ValidateStringBounds(layer.SourceRevision, new StringBounds(1, 200, $"layers[{i}].source_revision"), errors);
            }

            if (layer.LayerId is not null && layer.Version is not null
                && !seen.Add((layer.LayerId, layer.Version)))
            {
                errors.Add($"duplicate layer reference '{layer.LayerId}@{layer.Version}'.");
            }
        }
    }

    private static void ValidateRequests(IReadOnlyList<McpReplayableRequest>? requests, List<string> errors)
    {
        if (requests is not { Count: > 0 })
        {
            errors.Add("executed_requests must be a non-empty array.");
            return;
        }

        for (var i = 0; i < requests.Count; i++)
        {
            ValidateSingleRequest(requests[i], i, errors);
        }
    }

    private static void ValidateSingleRequest(McpReplayableRequest? request, int index, List<string> errors)
    {
        if (request is null)
        {
            errors.Add($"executed_requests[{index}] must be an object.");
            return;
        }

        if (!McpReplayableRequestSanitizer.AllowedProtocols.Contains(request.Protocol ?? string.Empty))
        {
            errors.Add($"executed_requests[{index}].protocol is invalid.");
        }

        if (!McpReplayableRequestSanitizer.AllowedMethods.Contains(request.Method ?? string.Empty))
        {
            errors.Add($"executed_requests[{index}].method is invalid.");
        }

        if (!PathRegex().IsMatch(request.Path ?? string.Empty))
        {
            errors.Add($"executed_requests[{index}].path must be a sanitized absolute path without query or fragment.");
        }

        if (request.QueryCanonical is not null)
        {
            ValidateQueryCanonical(request.QueryCanonical, index, errors);
        }

        ValidateQueryDigest(request, index, errors);

        if (request.BodySha256 is not null && !Sha256DigestRegex().IsMatch(request.BodySha256))
        {
            errors.Add($"executed_requests[{index}].body_sha256 must be a lowercase sha256 digest.");
        }

        if (!Sha256DigestRegex().IsMatch(request.ResponseSha256 ?? string.Empty))
        {
            errors.Add($"executed_requests[{index}].response_sha256 must be a lowercase sha256 digest.");
        }
    }

    private static void ValidateQueryCanonical(string query, int index, List<string> errors)
    {
        if (query.Length > McpReplayableRequestSanitizer.MaxCanonicalQueryLength)
        {
            errors.Add($"executed_requests[{index}].query_canonical exceeds max length.");
            return;
        }

        foreach (var segment in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = segment.IndexOf('=');
            var rawKey = eq >= 0 ? segment[..eq] : segment;
            if (McpReplayableRequestSanitizer.IsForbiddenSecretKey(rawKey))
            {
                errors.Add($"executed_requests[{index}].query_canonical must not contain credentials.");
                return;
            }
        }
    }

    private static void ValidateQueryDigest(McpReplayableRequest request, int index, List<string> errors)
    {
        if (request.QueryCanonicalSha256 is null)
        {
            return;
        }

        if (!Sha256DigestRegex().IsMatch(request.QueryCanonicalSha256))
        {
            errors.Add($"executed_requests[{index}].query_canonical_sha256 must be a lowercase sha256 digest.");
        }

        if (request.QueryCanonical is not null)
        {
            errors.Add($"executed_requests[{index}] must not carry both query_canonical and query_canonical_sha256.");
        }
    }

    private static void ValidateTopLevelDigestsAndIds(
        McpAnswerProvenanceEnvelope envelope,
        JsonElement? expectedResultPayload,
        List<string> errors)
    {
        if (!Sha256DigestRegex().IsMatch(envelope.ResultDigest ?? string.Empty))
        {
            errors.Add("result_digest must be a lowercase sha256 digest.");
        }
        else if (expectedResultPayload is { } expected)
        {
            var actualDigest = McpCanonicalDigest.Compute(expected);
            if (!string.Equals(envelope.ResultDigest, actualDigest, StringComparison.Ordinal))
            {
                errors.Add($"result_digest mismatch: expected '{actualDigest}', found '{envelope.ResultDigest}'.");
            }
        }

        if (!ReceiptIdRegex().IsMatch(envelope.ReceiptId ?? string.Empty))
        {
            errors.Add("receipt_id is invalid.");
        }

        if (envelope.EvidenceReceiptSchema is not null
            && !string.Equals(envelope.EvidenceReceiptSchema, McpAnswerProvenanceConstants.EvidenceReceiptSchema, StringComparison.Ordinal))
        {
            errors.Add($"evidence_receipt_schema must equal '{McpAnswerProvenanceConstants.EvidenceReceiptSchema}'.");
        }

        if (envelope.LegacyProvenanceUri is not null
            && !LegacyProvenanceUriRegex().IsMatch(envelope.LegacyProvenanceUri))
        {
            errors.Add("legacy_provenance_uri must match honua://results/<id>/provenance.");
        }
    }

    private static void ValidateGeoprocessing(McpGeoprocessingProvenance gp, List<string> errors)
    {
        if (!JobIdRegex().IsMatch(gp.JobId ?? string.Empty))
        {
            errors.Add("geoprocessing.job_id is invalid.");
        }

        if (gp.Status is not null && !AllowedGeoprocessingStatuses.Contains(gp.Status))
        {
            errors.Add("geoprocessing.status is invalid.");
        }

        if (gp.Artifacts is null)
        {
            errors.Add("geoprocessing.artifacts must be an array.");
            return;
        }

        for (var i = 0; i < gp.Artifacts.Count; i++)
        {
            var artifact = gp.Artifacts[i];
            if (artifact is null)
            {
                errors.Add($"geoprocessing.artifacts[{i}] must be an object.");
                continue;
            }

            ValidateStringBounds(artifact.ArtifactId, new StringBounds(1, 200, $"geoprocessing.artifacts[{i}].artifact_id"), errors);
            if (artifact.Sha256 is not null && !Sha256DigestRegex().IsMatch(artifact.Sha256))
            {
                errors.Add($"geoprocessing.artifacts[{i}].sha256 must be a lowercase sha256 digest.");
            }

            if (artifact.ReferenceSha256 is not null && !Sha256DigestRegex().IsMatch(artifact.ReferenceSha256))
            {
                errors.Add($"geoprocessing.artifacts[{i}].reference_sha256 must be a lowercase sha256 digest.");
            }

            if (artifact.Bytes is < 0)
            {
                errors.Add($"geoprocessing.artifacts[{i}].bytes must be a non-negative integer.");
            }
        }
    }

    private readonly record struct StringBounds(int MinLength, int MaxLength, string Field);

    private static void ValidateStringBounds(string? value, StringBounds bounds, List<string> errors)
    {
        if (value is null || value.Length < bounds.MinLength || value.Length > bounds.MaxLength)
        {
            errors.Add($"{bounds.Field} must have length in [{bounds.MinLength}, {bounds.MaxLength}].");
        }
    }

    [GeneratedRegex("^[0-9a-f]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha40Regex();

    [GeneratedRegex("^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256DigestRegex();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:/-]{0,199}$", RegexOptions.CultureInvariant)]
    private static partial Regex ReceiptIdRegex();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex JobIdRegex();

    [GeneratedRegex(@"^/[^\s?#]*$", RegexOptions.CultureInvariant)]
    private static partial Regex PathRegex();

    [GeneratedRegex("^honua://results/[A-Za-z0-9._-]+/provenance$", RegexOptions.CultureInvariant)]
    private static partial Regex LegacyProvenanceUriRegex();
}
