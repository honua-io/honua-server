// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

// A stored submitter snapshot or custom-code owner scope decides what background work may read or mint,
// so the record carries a seal over each, bound to that record and the work it authorizes. A snapshot
// whose seal does not verify is not used: the work then has no trusted context and every reader refuses
// it. The unverified snapshot is kept and written back unchanged, so a node without the key ring does
// not erase what it cannot check.
internal static class ExecutionJobSubmitterSeal
{
    private const string OwnerScopeDigestDomain = "honua.custom-code-owner-scope.v1";

    // Sealed before job secrets are protected and verified after they are read back, so the spec is bound in plain form.
    public static ExecutionJobRecord Seal(ExecutionJobRecord job, IExecutionJobSecretProtector protector)
        => job with { Audit = SealAudit(job.Audit, JobBinding(job), protector) };

    public static ExecutionJobRecord Verify(ExecutionJobRecord job, IExecutionJobSecretProtector protector)
        => job with { Audit = VerifyAudit(job.Audit, JobBinding(job), protector) };

    public static OperationAuditInfo SealAudit(OperationAuditInfo audit, string binding, IExecutionJobSecretProtector protector)
    {
        audit = SealSubmitter(audit, binding, protector);
        return SealCustomCodeOwnerScope(audit, binding, protector);
    }

    // Verified seals are dropped from the record read back: they are recomputed on every write.
    public static OperationAuditInfo VerifyAudit(OperationAuditInfo audit, string binding, IExecutionJobSecretProtector protector)
    {
        audit = VerifySubmitter(audit, binding, protector);
        return VerifyCustomCodeOwnerScope(audit, binding, protector);
    }

    public static string SealSnapshot(IExecutionJobSecretProtector protector, string binding, JobSecurityContext snapshot)
        => protector.Seal(JobSecurityContextDigest.Compute(binding, snapshot));

    public static bool Verifies(IExecutionJobSecretProtector protector, string binding, StoredSnapshot stored)
        => stored.Seal is not null && protector.VerifySeal(JobSecurityContextDigest.Compute(binding, stored.Snapshot), stored.Seal);

    internal static string SealOwnerScope(IExecutionJobSecretProtector protector, string binding, CustomCodeOwnerScope ownerScope)
        => protector.Seal(ComputeOwnerScopeDigest(binding, ownerScope));

    internal static bool VerifiesOwnerScope(
        IExecutionJobSecretProtector protector,
        string binding,
        SealedOwnerScope sealedScope)
        => sealedScope.Seal is not null
            && protector.VerifySeal(ComputeOwnerScopeDigest(binding, sealedScope.OwnerScope), sealedScope.Seal);

    private static OperationAuditInfo SealSubmitter(OperationAuditInfo audit, string binding, IExecutionJobSecretProtector protector)
    {
        if (audit.SubmitterSecurityContext is { } submitter)
        {
            return audit with { SubmitterSecurityContextSeal = SealSnapshot(protector, binding, submitter) };
        }

        return audit.UnverifiedSubmitterSecurityContext is { } unverified
            ? audit with { SubmitterSecurityContext = unverified }
            : audit with { SubmitterSecurityContextSeal = null };
    }

    private static OperationAuditInfo VerifySubmitter(OperationAuditInfo audit, string binding, IExecutionJobSecretProtector protector)
    {
        if (audit.SubmitterSecurityContext is not { } submitter)
        {
            return audit;
        }

        return Verifies(protector, binding, new StoredSnapshot(submitter, audit.SubmitterSecurityContextSeal))
            ? audit with { SubmitterSecurityContextSeal = null }
            : audit with { SubmitterSecurityContext = null, UnverifiedSubmitterSecurityContext = submitter };
    }

    private static OperationAuditInfo SealCustomCodeOwnerScope(OperationAuditInfo audit, string binding, IExecutionJobSecretProtector protector)
    {
        if (audit.CustomCodeOwnerScope is { } ownerScope)
        {
            return audit with { CustomCodeOwnerScopeSeal = SealOwnerScope(protector, binding, ownerScope) };
        }

        return audit.UnverifiedCustomCodeOwnerScope is { } unverified
            ? audit with { CustomCodeOwnerScope = unverified }
            : audit with { CustomCodeOwnerScopeSeal = null };
    }

    private static OperationAuditInfo VerifyCustomCodeOwnerScope(OperationAuditInfo audit, string binding, IExecutionJobSecretProtector protector)
    {
        if (audit.CustomCodeOwnerScope is not { } ownerScope)
        {
            return audit;
        }

        return VerifiesOwnerScope(protector, binding, new SealedOwnerScope(ownerScope, audit.CustomCodeOwnerScopeSeal))
            ? audit with { CustomCodeOwnerScopeSeal = null }
            : audit with { CustomCodeOwnerScope = null, UnverifiedCustomCodeOwnerScope = ownerScope };
    }

    private static string ComputeOwnerScopeDigest(string binding, CustomCodeOwnerScope ownerScope)
    {
        var canonical = JobSecurityContextDigest.CanonicalJson(
            JsonSerializer.Serialize(ownerScope, ControlPlaneJsonContext.Default.CustomCodeOwnerScope));
        var payload = JobSecurityContextDigest.Binding(OwnerScopeDigestDomain, binding, canonical);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private static string JobBinding(ExecutionJobRecord job)
        => JobSecurityContextDigest.Binding(
            "honua.execution-job.submitter.v1",
            job.OperationId,
            job.Audit.RequestedBy,
            JsonSerializer.Serialize(job.Spec, ControlPlaneJsonContext.Default.ExecutionJobSpec));
}

// A stored snapshot and the seal stored with it.
internal readonly record struct StoredSnapshot(JobSecurityContext Snapshot, string? Seal);

// A stored custom-code owner scope and the seal stored with it.
internal readonly record struct SealedOwnerScope(CustomCodeOwnerScope OwnerScope, string? Seal);
