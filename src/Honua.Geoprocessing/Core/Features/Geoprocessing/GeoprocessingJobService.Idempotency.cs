// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Shared.Services;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.Execution;
using Honua.Geoprocessing.ProcessRelease;
using Honua.Infrastructure;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.ControlPlane;
using Microsoft.Extensions.Options;

namespace Honua.Geoprocessing;

internal sealed partial class GeoprocessingJobService
{
    private IExecutionJobStore RequireJobStore()
        => _jobStore ?? throw GeoprocessingStoreUnavailableException.ForCause(
            _substrateOptions.Classify(jobStorePresent: false, jobQueuePresent: false));

    internal static string CreateJobId(string? idempotencyKey, string? ownerId = null, string? tenantId = null)
        => JobOwnershipSecurity.CreateJobId("gp", idempotencyKey, ownerId, tenantId);

    internal static string CreateRequestFingerprint(AnalysisPlan plan)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("planId", plan.PlanId);
            writer.WriteString("intentId", plan.IntentId);

            writer.WriteStartArray("steps");
            foreach (var step in plan.Steps)
            {
                writer.WriteStartObject();
                writer.WriteString("stepId", step.StepId);
                writer.WriteString("kind", step.Kind.ToString());
                writer.WriteString("processId", step.ProcessId ?? "");

                writer.WriteStartArray("inputs");
                foreach (var kv in step.Inputs.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    writer.WriteStartObject();
                    writer.WriteString("Key", kv.Key);
                    writer.WriteString("Value", kv.Value);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();

                // Preserve the pre-raster fingerprint byte shape for legacy plans. This is a
                // rolling-deployment contract: jobs submitted before typed raster bindings existed
                // omitted the property, so emitting an empty array would make a retry conflict with
                // its already-durable idempotency record.
                if (step.RasterSources.Count > 0)
                {
                    writer.WriteStartArray("rasterSources");
                    foreach (var source in step.RasterSources.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("Key", source.Key);
                        writer.WriteString("Descriptor", RasterSourceJson.Serialize(source.Value));
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }

                writer.WriteStartArray("dependsOn");
                foreach (var d in step.DependsOn.OrderBy(d => d, StringComparer.Ordinal))
                {
                    writer.WriteStringValue(d);
                }
                writer.WriteEndArray();

                writer.WriteEndObject();
            }
            writer.WriteEndArray();

            writer.WriteStartArray("outputs");
            foreach (var o in plan.Outputs.Select(o => o.ToString()).OrderBy(o => o, StringComparer.Ordinal))
            {
                writer.WriteStringValue(o);
            }
            writer.WriteEndArray();

            // Workspace, overwrite, output CRS, and OGC output selection are compared from
            // the durable spec in EnsureMatchingIdempotentRequest. They are not written here:
            // an empty object would change this rolling-deployment byte shape and make a retry
            // of an already-stored plan with no protocol controls conflict with itself.
            writer.WriteEndObject();
        }

        // Hash the MemoryStream's internal buffer directly via the span overload instead
        // of buffer.ToArray(), which would copy the whole written payload just to hand it
        // to SHA256.HashData.
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length))).ToLowerInvariant();
    }

    private static void EnsureGPServerReplayBinding(
        ExecutionJobRecord existing, GPServerExecutionContext? execution, ClaimsPrincipal principal)
    {
        if (execution?.IsGranted(principal) == true
            && (!HasGPServerJobGrant(existing, execution.ServiceId, execution.TaskName, principal)
                || !string.Equals(existing.Spec.GPServerBinding?.ProcessId, execution.ProcessId, StringComparison.Ordinal)))
        {
            // Check before redispatch as well as before returning: same-owner/same-plan
            // fingerprints do not establish a GP binding for legacy or other-protocol jobs.
            throw new GeoprocessingIdempotencyConflictException(existing.OperationId);
        }
    }

    private static void EnsureMatchingIdempotentRequest(
        ExecutionJobRecord existing,
        string requestFingerprint,
        string? ownerId,
        string? tenantId,
        IReadOnlyDictionary<string, string>? protocolMetadata)
        => EnsureMatchingIdempotentRequest(
            existing,
            requestFingerprint,
            JobOwnershipSecurity.MatchesSubmitter(existing.Audit, ownerId, tenantId),
            protocolMetadata);

    private static void EnsureMatchingIdempotentRequest(
        ExecutionJobRecord existing,
        string requestFingerprint,
        bool ownedByCaller,
        IReadOnlyDictionary<string, string>? protocolMetadata)
    {
        // Reject cross-principal replay: a different caller must not silently
        // receive another principal's job via an idempotency-key collision.
        if (!ownedByCaller)
        {
            throw new GeoprocessingIdempotencyConflictException(existing.OperationId);
        }

        var existingFingerprint = existing.Audit.RequestFingerprint;
        if (string.IsNullOrWhiteSpace(existingFingerprint)
            || !string.Equals(existingFingerprint, requestFingerprint, StringComparison.Ordinal)
            || !ProtocolControlsMatch(existing.Spec.Parameters, protocolMetadata))
        {
            throw new GeoprocessingIdempotencyConflictException(existing.OperationId);
        }
    }

    private static IReadOnlyDictionary<string, string>? ResolveEffectiveProtocolControls(
        IReadOnlyDictionary<string, string>? requested,
        ExecutionJobDefinition? workload)
    {
        if (workload is null)
        {
            return requested;
        }

        var effective = requested is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(requested);
        foreach (var entry in workload.Parameters)
        {
            // These controls are adapter inputs, never server-stamped plan or admission keys.
            // BuildSpec gives a declared workload value precedence whether requested or omitted.
            if (IsProtocolControl(entry.Key))
            {
                effective[entry.Key] = entry.Value;
            }
        }

        return effective;
    }

    private const string ReleaseControlDefaultPrefix = "honua.release.workload_control.";

    private static bool IsProtocolControl(string key)
        => key is GeoprocessingProtocolMetadataKeys.GPServerWorkspace
            or GeoprocessingProtocolMetadataKeys.GPServerOverwriteOutput
            or GeoprocessingProtocolMetadataKeys.GPServerOutSr
            || IsOutputSelectionKey(key);

    private static bool ProtocolControlsMatch(
        IReadOnlyDictionary<string, string> stored,
        IReadOnlyDictionary<string, string>? requested)
    {
        if (stored.ContainsKey(GpProcessReleaseAdmission.ReleaseLockDigestParam))
        {
            var effective = requested is null
                ? new Dictionary<string, string>()
                : new Dictionary<string, string>(requested);
            foreach (var entry in stored)
            {
                if (entry.Key.StartsWith(ReleaseControlDefaultPrefix, StringComparison.Ordinal))
                {
                    effective[entry.Key[ReleaseControlDefaultPrefix.Length..]] = entry.Value;
                }
            }

            requested = effective;
        }

        return ScalarControlMatches(stored, requested, GeoprocessingProtocolMetadataKeys.GPServerWorkspace)
            && ScalarControlMatches(stored, requested, GeoprocessingProtocolMetadataKeys.GPServerOverwriteOutput)
            && ScalarControlMatches(stored, requested, GeoprocessingProtocolMetadataKeys.GPServerOutSr)
            && ScalarControlMatches(stored, requested, GpProcessReleaseAdmission.ProcessParam)
            && ReleaseInputsMatch(stored, requested)
            && OutputSelectionMatches(stored, requested);
    }

    private static bool ReleaseInputsMatch(
        IReadOnlyDictionary<string, string> stored,
        IReadOnlyDictionary<string, string>? requested)
    {
        if (requested is null || !requested.ContainsKey(GpProcessReleaseAdmission.ProcessParam))
        {
            return true;
        }

        // Compare explicit code and input values with the admitted spec, never the
        // current binding. Omitted release-derived values remain valid on replay.
        foreach (var pair in requested)
        {
            if (pair.Key.StartsWith("customcode.", StringComparison.Ordinal)
                && (!stored.TryGetValue(pair.Key, out var value)
                    || !string.Equals(value, pair.Value?.Trim(), StringComparison.Ordinal)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ScalarControlMatches(
        IReadOnlyDictionary<string, string> stored,
        IReadOnlyDictionary<string, string>? requested,
        string key)
    {
        var storedPresent = stored.TryGetValue(key, out var storedValue);
        string? requestedValue = null;
        var requestedPresent = requested is not null && requested.TryGetValue(key, out requestedValue);
        return storedPresent == requestedPresent
            && (!storedPresent || string.Equals(storedValue, requestedValue, StringComparison.Ordinal));
    }

    private static bool OutputSelectionMatches(
        IReadOnlyDictionary<string, string> stored,
        IReadOnlyDictionary<string, string>? requested)
    {
        var requestedCount = 0;
        if (requested is not null)
        {
            foreach (var entry in requested)
            {
                if (!IsOutputSelectionKey(entry.Key))
                {
                    continue;
                }

                requestedCount++;
                if (!stored.TryGetValue(entry.Key, out var storedValue)
                    || !string.Equals(storedValue, entry.Value, StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        var storedCount = 0;
        foreach (var entry in stored)
        {
            if (IsOutputSelectionKey(entry.Key))
            {
                storedCount++;
            }
        }

        return storedCount == requestedCount;
    }

    private static bool IsOutputSelectionKey(string key)
    {
        if (!key.StartsWith(GeoprocessingProtocolMetadataKeys.OutputNamePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var index = key.AsSpan(GeoprocessingProtocolMetadataKeys.OutputNamePrefix.Length);
        return !index.IsEmpty && !index.ContainsAnyExceptInRange('0', '9');
    }

    private static void EnsureSubmissionDidNotRollback(ExecutionJobRecord existing)
    {
        if (ExecutionJobSubmissionHelper.IsSubmissionRollback(existing))
        {
            throw new GeoprocessingIdempotencyConflictException(
                existing.OperationId,
                $"Job '{existing.OperationId}' submission previously failed before queueing. Retry with a new idempotency key.");
        }
    }
}
