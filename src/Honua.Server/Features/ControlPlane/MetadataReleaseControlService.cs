// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Honua.Core.Exceptions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Operations.Domain;

namespace Honua.ControlPlane;

internal sealed partial class MetadataReleaseControlService(
    IEnumerable<IWorkflowOperationStore> workflowStores)
{
    private const int MaxPackageIdLength = 128;
    private const int MaxTargetEnvironmentLength = 128;
    private const int MaxResourceSemanticIdLength = 256;
    private const int MaxFieldNameLength = 128;
    private const int MaxFieldTypeLength = 64;
    private const int MaxScriptIdLength = 160;
    private const int MaxWorkloadIdLength = 128;
    private const int MaxReasonLength = 512;
    private const int MaxIdempotencyKeyLength = 128;
    private const int MaxCorrelationIdLength = 128;
    private const int MaxDataPopulateFieldsCount = 64;

    private readonly IWorkflowOperationStore? _workflowStore = workflowStores.FirstOrDefault();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FieldIdentifierPattern();

    public sealed class DeployMetadataReleaseRequest
    {
        public required MetadataReleaseExecutionPlan Plan { get; init; }
        public required WorkflowOperationRecord Parent { get; init; }
        public string? DeployOperationId { get; init; }
    }

    public async Task<WorkflowOperationRecord> CreateForDeployAsync(
        DeployMetadataReleaseRequest request,
        CancellationToken cancellationToken = default)
    {
        var created = await CreateAsync(
                request.Plan,
                request.Parent.Audit.RequestedBy,
                $"Coordinated release {request.Parent.OperationId} DB schema + metadata activation.",
                idempotencyKey: $"{request.Parent.OperationId}-metadata",
                correlationId: request.Parent.Audit.CorrelationId,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return await LinkDeployOperationAsync(created, request.DeployOperationId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<WorkflowOperationRecord> LinkDeployOperationAsync(
        WorkflowOperationRecord created,
        string? deployOperationId,
        CancellationToken cancellationToken)
    {
        var normalized = string.IsNullOrWhiteSpace(deployOperationId) ? null : deployOperationId.Trim();
        if (normalized is null || _workflowStore is null || created.MetadataRelease is null)
        {
            return created;
        }

        var current = created;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (current.MetadataRelease is null || !string.IsNullOrWhiteSpace(current.MetadataRelease.DeployOperationId))
            {
                return current;
            }

            var updated = current with
            {
                MetadataRelease = current.MetadataRelease with { DeployOperationId = normalized },
            };
            if (await _workflowStore.TrySetAsync(updated, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return updated with { Version = current.Version + 1 };
            }

            current = await _workflowStore.GetAsync(created.OperationId, cancellationToken).ConfigureAwait(false) ?? created;
        }

        return current;
    }

    public async Task<WorkflowOperationRecord> CreateAsync(
        MetadataReleaseExecutionPlan plan,
        string? requestedBy,
        string? reason,
        string? idempotencyKey,
        string? correlationId,
        string? rootProvisioningOperationId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ValidatePlan(plan);
        ValidateAuditFields(reason, idempotencyKey, correlationId);
        var root = RootProvisioningOperationIds.Normalize(rootProvisioningOperationId);
        EnsureDurableStoreConfigured();

        var now = DateTimeOffset.UtcNow;
        var normalizedIdempotencyKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();
        var operationId = CreateOperationId(plan.PackageId, normalizedIdempotencyKey);
        var requestFingerprint = CreateRequestFingerprint(plan, root);

        var release = new MetadataReleaseContext
        {
            PackageId = plan.PackageId,
            DesiredRevision = plan.PackageId,
            TargetEnvironment = plan.TargetEnvironment,
            CurrentStage = MetadataReleaseStage.Preflight,
            ExecutionPlan = plan,
            RootProvisioningOperationId = root,
        };

        var operation = new WorkflowOperationRecord
        {
            OperationId = operationId,
            Kind = WorkflowOperationKind.MetadataRelease,
            Status = WorkflowOperationStatus.Submitted,
            CreatedAt = now,
            UpdatedAt = now,
            CurrentPhase = "Submitted additive metadata-release lifecycle; awaiting preflight.",
            RootProvisioningOperationId = root,
            Audit = new OperationAuditInfo
            {
                RequestedBy = requestedBy,
                Reason = reason,
                IdempotencyKey = normalizedIdempotencyKey,
                CorrelationId = correlationId,
                RequestFingerprint = requestFingerprint
            },
            Concurrency = new OperationConcurrencyPolicy
            {
                PartitionKey = $"{plan.TargetEnvironment}:metadata-release:{plan.ResourceSemanticId}",
                RequiresExclusiveLease = true
            },
            MetadataRelease = release
        };

        var created = await TryReuseLegacyAsync(
            new LegacyLookup(normalizedIdempotencyKey, root, requestFingerprint), cancellationToken).ConfigureAwait(false);
        if (created is not null)
        {
            return created;
        }

        var inserted = await _workflowStore!.TryCreateAsync(operation, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!inserted)
        {
            var existing = await _workflowStore.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
            if (existing != null)
            {
                // An idempotency key deterministically maps to one operation id. Guard against a
                // replay that reuses the key for a different package/resource/field or a different
                // provisioning root: returning the prior operation in that case would report success
                // while silently dropping the new request.
                RootProvisioningOperationIds.RejectRelabel(existing.RootProvisioningOperationId, root);
                EnsureMatchingIdempotentRequest(existing, normalizedIdempotencyKey, requestFingerprint);
                return existing;
            }

            throw new InvalidOperationException("Failed to durably record the metadata release operation.");
        }

        return operation;
    }

    private readonly record struct LegacyLookup(string? IdempotencyKey, string? RootProvisioningOperationId, string RequestFingerprint);

    private async Task<WorkflowOperationRecord?> TryReuseLegacyAsync(
        LegacyLookup lookup,
        CancellationToken cancellationToken)
    {
        if (lookup.IdempotencyKey is null)
        {
            return null;
        }

        var legacyId = CreateLegacyOperationId("metadata-release", lookup.IdempotencyKey);
        if (legacyId is null)
        {
            return null;
        }

        var legacy = await _workflowStore!.GetAsync(legacyId, cancellationToken).ConfigureAwait(false);
        if (legacy is null)
        {
            return null;
        }

        RootProvisioningOperationIds.RejectRelabel(legacy.RootProvisioningOperationId, lookup.RootProvisioningOperationId);
        EnsureMatchingIdempotentRequest(legacy, lookup.IdempotencyKey, lookup.RequestFingerprint);
        return legacy;
    }

    private static void EnsureMatchingIdempotentRequest(
        WorkflowOperationRecord existing,
        string? idempotencyKey,
        string requestFingerprint)
    {
        if ((string.Equals(existing.Audit.RequestFingerprint, requestFingerprint, StringComparison.Ordinal) ||
             StoresTheSameRequest(existing, requestFingerprint)) &&
            string.Equals(existing.Audit.IdempotencyKey, idempotencyKey, StringComparison.Ordinal))
        {
            return;
        }

        throw new ResourceConflictException(
            $"Idempotency key '{existing.Audit.IdempotencyKey}' is already associated with a different metadata-release request.");
    }

    // Builds can hash a request differently, so the stored request decides when the fingerprints differ.
    private static bool StoresTheSameRequest(WorkflowOperationRecord existing, string requestFingerprint)
        => existing.MetadataRelease?.ExecutionPlan is { } storedPlan &&
            string.Equals(
                CreateRequestFingerprint(storedPlan, existing.RootProvisioningOperationId), requestFingerprint, StringComparison.Ordinal);

    private static string CreateRequestFingerprint(MetadataReleaseExecutionPlan plan, string? rootProvisioningOperationId)
    {
        var builder = new StringBuilder();
        AppendPlanFingerprintFields(builder, plan);
        if (rootProvisioningOperationId is not null)
        {
            AppendFingerprintField(builder, "root", rootProvisioningOperationId);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    internal static void AppendFingerprintField(StringBuilder builder, string name, string? value)
    {
        if (value is null)
        {
            builder.Append(name).Append("=null\n");
            return;
        }

        var normalized = value.Trim();
        builder.Append(name)
            .Append('=')
            .Append(normalized.Length)
            .Append(':')
            .Append(normalized)
            .Append('\n');
    }

    internal static void AppendPlanFingerprintFields(StringBuilder builder, MetadataReleaseExecutionPlan plan)
    {
        AppendFingerprintField(builder, "package", plan.PackageId);
        AppendFingerprintField(builder, "environment", plan.TargetEnvironment);
        AppendFingerprintField(builder, "resource", plan.ResourceSemanticId);
        AppendFingerprintField(builder, "field", plan.NewFieldName);
        AppendFingerprintField(builder, "dataPopulate", plan.DataPopulateWorkloadId);

        var dataPopulateFields = plan.DataPopulateFields ?? [];
        AppendFingerprintField(
            builder,
            "dataPopulateFieldsCount",
            dataPopulateFields.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var field in dataPopulateFields)
        {
            AppendFingerprintField(builder, "dataPopulateField", field);
        }

        AppendFingerprintField(builder, "scriptId", plan.Script.ScriptId);
        AppendFingerprintField(builder, "scriptReversible", plan.Script.Reversible ? "1" : "0");
        AppendScriptOperations(builder, "forwardOp", plan.Script.ForwardOperations ?? []);
        AppendScriptOperations(builder, "inverseOp", plan.Script.InverseOperations ?? []);
    }

    private static void AppendScriptOperations(
        StringBuilder builder,
        string prefix,
        IReadOnlyList<MetadataReleaseScriptOperation> operations)
    {
        AppendFingerprintField(
            builder,
            $"{prefix}Count",
            operations.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var op in operations)
        {
            AppendFingerprintField(builder, $"{prefix}.kind", op.Kind.ToString());
            AppendFingerprintField(builder, $"{prefix}.resource", op.ResourceSemanticId);
            AppendFingerprintField(builder, $"{prefix}.field", op.FieldName);
            AppendFingerprintField(builder, $"{prefix}.type", op.FieldType);
            AppendFingerprintField(builder, $"{prefix}.nullable", op.Nullable ? "1" : "0");
        }
    }

    public async Task<WorkflowOperationRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default)
    {
        EnsureDurableStoreConfigured();
        return await _workflowStore!.GetAsync(operationId, cancellationToken).ConfigureAwait(false);
    }

    internal static string CreateOperationId(string packageId, string? idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            var packageSlug = NormalizeOperationIdSlug(packageId);
            return packageSlug is null
                ? $"metadata-release-{Guid.NewGuid():N}"
                : $"metadata-release-{packageSlug}-{Guid.NewGuid():N}";
        }

        return CreateHashedOperationId("metadata-release", idempotencyKey);
    }

    internal static string CreateHashedOperationId(string prefix, string key)
    {
        var normalizedKey = key.Trim();
        var slug = NormalizeOperationIdSlug(normalizedKey) ?? "key";
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedKey));
        var hash = Convert.ToHexStringLower(hashBytes.AsSpan(0, 6));
        return $"{prefix}-{slug}-{hash}";
    }

    internal static string? CreateLegacyOperationId(string prefix, string key)
    {
        var slug = NormalizeOperationIdSlug(key.Trim());
        return slug is null ? null : $"{prefix}-{slug}";
    }

    private static string? NormalizeOperationIdSlug(string value)
    {
        var slug = UnsafeOperationIdCharacters().Replace(value.ToLowerInvariant(), "-").Trim('-');
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        if (slug.Length > 48)
        {
            slug = slug[..48].Trim('-');
        }

        return string.IsNullOrWhiteSpace(slug) ? null : slug;
    }

    [GeneratedRegex("[^a-z0-9]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeOperationIdCharacters();

    private void EnsureDurableStoreConfigured()
    {
        if (_workflowStore == null)
        {
            throw new InvalidOperationException("Metadata release operations require PostgreSQL-backed durable storage.");
        }
    }

    internal static void ValidatePlan(MetadataReleaseExecutionPlan plan)
    {
        ValidateRequiredBoundedText(plan.PackageId, "packageId", MaxPackageIdLength);
        ValidateRequiredBoundedText(plan.TargetEnvironment, "targetEnvironment", MaxTargetEnvironmentLength);
        ValidateRequiredBoundedText(plan.ResourceSemanticId, "resourceSemanticId", MaxResourceSemanticIdLength);
        ValidateFieldIdentifier(plan.NewFieldName, "newFieldName");
        ValidateOptionalBoundedText(plan.DataPopulateWorkloadId, "dataPopulateWorkloadId", MaxWorkloadIdLength);
        ValidateDataPopulateFields(plan.DataPopulateFields);
        ValidateScript(plan.Script);
    }

    internal static void ValidateAuditFields(string? reason, string? idempotencyKey, string? correlationId)
    {
        ValidateOptionalBoundedText(reason, "reason", MaxReasonLength);
        ValidateOptionalBoundedText(idempotencyKey, "idempotencyKey", MaxIdempotencyKeyLength);
        ValidateOptionalBoundedText(correlationId, "correlationId", MaxCorrelationIdLength);
    }

    private static void ValidateDataPopulateFields(IReadOnlyList<string>? fields)
    {
        if (fields is null)
        {
            return;
        }

        if (fields.Count > MaxDataPopulateFieldsCount)
        {
            throw new ArgumentException($"dataPopulateFields must contain {MaxDataPopulateFieldsCount} entries or fewer.");
        }

        foreach (var field in fields)
        {
            ValidateFieldIdentifier(field, "dataPopulateFields");
        }
    }

    private static void ValidateScript(MetadataReleaseScript? script)
    {
        if (script is null)
        {
            return;
        }

        ValidateRequiredBoundedText(script.ScriptId, "scriptId", MaxScriptIdLength);

        if (script.ForwardOperations is null)
        {
            return;
        }

        foreach (var operation in script.ForwardOperations)
        {
            ValidateRequiredBoundedText(operation.ResourceSemanticId, "resourceSemanticId", MaxResourceSemanticIdLength);
            ValidateFieldIdentifier(operation.FieldName, "newFieldName");
            ValidateOptionalBoundedText(operation.FieldType, "newFieldType", MaxFieldTypeLength);
        }
    }

    private static void ValidateFieldIdentifier(string? value, string fieldLabel)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{fieldLabel} is required.");
        }

        if (value.Length > MaxFieldNameLength || !FieldIdentifierPattern().IsMatch(value))
        {
            throw new ArgumentException(
                $"{fieldLabel} must be a valid SQL field identifier (ASCII letter or '_' followed by letters, digits, or '_', max {MaxFieldNameLength} characters).");
        }
    }

    private static void ValidateRequiredBoundedText(string? value, string fieldLabel, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{fieldLabel} is required.");
        }

        ValidateBoundedTextCore(value, fieldLabel, maxLength);
    }

    private static void ValidateOptionalBoundedText(string? value, string fieldLabel, int maxLength)
    {
        if (value is null)
        {
            return;
        }

        ValidateBoundedTextCore(value, fieldLabel, maxLength);
    }

    private static void ValidateBoundedTextCore(string value, string fieldLabel, int maxLength)
    {
        if (value.Length > maxLength)
        {
            throw new ArgumentException($"{fieldLabel} must be {maxLength} characters or fewer.");
        }

        foreach (var ch in value)
        {
            if (char.IsControl(ch) || ch is '\u0085' or '\u2028' or '\u2029')
            {
                throw new ArgumentException($"{fieldLabel} must not contain control characters.");
            }
        }
    }
}
