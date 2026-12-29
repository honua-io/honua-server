// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.ProcessRelease;
using Microsoft.Extensions.Options;

namespace Honua.Geoprocessing;

internal sealed class CustomCodeJobSubmissionGate
{
    private readonly ILogger<GeoprocessingJobService> _logger;
    private readonly IScopedJobTokenIssuer? _scopedJobTokenIssuer;
    private readonly IOptionsMonitor<CustomCodeOptions>? _customCodeOptions;
    private readonly CustomCodeSubmitCoordinator? _coordinator;
    private readonly GpProcessReleaseAdmission? _releaseAdmission;
    private readonly IExecutionJobDefinitionRegistry? _workloads;
    private readonly ICloudFileStorage? _artifactStorage;
    private readonly PackReleaseProcessCatalog? _packCatalog;
    private readonly ILicenseEntitlementService? _licenseService;

    internal PackReleaseProcessCatalog? PackCatalog => _packCatalog;

    internal ILicenseEntitlementService? LicenseService => _licenseService;

    public CustomCodeJobSubmissionGate(
        ILogger<GeoprocessingJobService> logger,
        IScopedJobTokenIssuer? scopedJobTokenIssuer = null,
        IOptionsMonitor<CustomCodeOptions>? customCodeOptions = null,
        ICustomCodeCommitSignatureVerifier? customCodeSignatureVerifier = null,
        GpProcessReleaseAdmission? releaseAdmission = null,
        IExecutionJobDefinitionRegistry? workloads = null,
        ICloudFileStorage? artifactStorage = null,
        PackReleaseProcessCatalog? packCatalog = null,
        ILicenseEntitlementService? licenseService = null)
    {
        _logger = logger;
        _artifactStorage = artifactStorage;
        _releaseAdmission = releaseAdmission;
        _workloads = workloads;
        _scopedJobTokenIssuer = scopedJobTokenIssuer;
        _customCodeOptions = customCodeOptions;
        _packCatalog = packCatalog;
        _licenseService = licenseService;
        _coordinator = scopedJobTokenIssuer is null
            ? null
            : new CustomCodeSubmitCoordinator(scopedJobTokenIssuer, customCodeSignatureVerifier);
    }

    public async Task<(CustomCodeOwnerScope OwnerScope, string Token, ExecutionJobDefinition? Workload)> ValidateMintAndInjectAsync(
        CustomCodeSubmission submission,
        ExecutionJobDefinition? workload,
        CancellationToken cancellationToken)
    {
        var principal = submission.Principal;
        var specParams = submission.SpecParams;
        if (_coordinator is null || _customCodeOptions is null)
        {
            throw new GeoprocessingValidationException(
                "Custom-code geoprocessing is not enabled on this server (no scoped-job token issuer is configured).");
        }

        if (_artifactStorage?.Provider is not (CloudStorageProvider.AwsS3 or CloudStorageProvider.AzureBlob))
        {
            throw new GeoprocessingValidationException("Custom-code jobs require durable cloud storage for the authenticated artifact broker.");
        }

        // Open-policy gate (PA-196): an unrestricted-repo execution surface requires admin
        // elevation. A non-admin caller is rejected even when Open is configured so that
        // arbitrary code execution from any HTTPS repo is never reachable by a normal user.
        if (_customCodeOptions.CurrentValue.RepoPolicy == CustomCodeRepoPolicy.Open
            && !principal.IsInRole("admin"))
        {
            throw new GeoprocessingAuthorizationException(requiresAuthentication: false);
        }

        // Release pinning: a submission that names a process is resolved
        // against its live binding before the custom-code parameters are validated, so the
        // validated repo/ref/entrypoint are the release's and the job keeps them on every retry.
        if (_releaseAdmission is not null)
        {
            await _releaseAdmission.ApplyAsync(specParams, cancellationToken).ConfigureAwait(false);
        }

        else if (specParams.ContainsKey(GpProcessReleaseAdmission.ProcessParam))
        {
            throw new GeoprocessingValidationException("Process release admission is not configured on this server.");
        }

        // Select the registered queue/backend configuration for this exact release before
        // minting credentials. A first-match custom-code workload can belong to another image.
        if (specParams.ContainsKey(GpProcessReleaseAdmission.ReleaseLockDigestParam))
        {
            var definitions = _workloads is null
                ? Array.Empty<ExecutionJobDefinition>()
                : await _workloads.ListAsync(cancellationToken).ConfigureAwait(false);
            workload = definitions.FirstOrDefault(definition =>
                definition.Kind == ExecutionJobKind.Geoprocessing
                && definition.TargetKind == BatchComputeTargetKind.AwsBatch
                && string.Equals(definition.RuntimeProfile, CustomCodeJobContract.RuntimeProfile, StringComparison.Ordinal)
                && specParams.TryGetValue(GpProcessReleaseAdmission.WorkerImageParam, out var image)
                && string.Equals(definition.ArtifactReference?.Trim(), image, StringComparison.Ordinal)
                && specParams.TryGetValue(GpProcessReleaseAdmission.AwsBatchJobDefinitionParam, out var arn)
                && definition.Parameters.Any(parameter =>
                    (parameter.Key == GpProcessReleaseAdmission.AwsBatchJobDefinitionParam
                        || parameter.Key.StartsWith(GpProcessReleaseAdmission.AwsBatchJobDefinitionParam + ".", StringComparison.Ordinal))
                    && string.Equals(parameter.Value?.Trim(), arn, StringComparison.Ordinal)));
            if (workload is null)
            {
                throw new GeoprocessingValidationException("The active process release requires a registered AWS Batch workload with its pinned image and job-definition revision.");
            }

            GpProcessReleaseAdmission.ApplyWorkloadManifest(specParams, workload.Parameters);
        }

        try
        {
            var result = await _coordinator.ValidateMintAndInjectAsync(
                submission, _customCodeOptions.CurrentValue, cancellationToken).ConfigureAwait(false);
            return (result.OwnerScope, result.Token, workload);
        }
        catch (CustomCodeSubmitRejectedException ex)
        {
            GeoprocessingServiceLog.DeclaredScopeRejected(_logger, ex.Message);
            throw new GeoprocessingValidationException(ex.Message);
        }
    }

    public async Task<(CustomCodeOwnerScope OwnerScope, ExecutionJobDefinition Workload)> PrepareManagedPackAsync(
        string jobId,
        System.Security.Claims.ClaimsPrincipal principal,
        Dictionary<string, string> specParams,
        JobSecurityContext securityContext,
        ActiveManagedPackRelease activePack,
        IReadOnlyDictionary<string, string> stepInputs,
        Honua.Core.Configuration.GpuPacksOptions gpuOptions,
        CancellationToken cancellationToken)
    {
        if (_scopedJobTokenIssuer is null)
        {
            throw new GeoprocessingValidationException(
                "Managed GPU packs require a configured scoped-job token issuer for broker authentication.");
        }

        if (_artifactStorage?.Provider is not (CloudStorageProvider.AwsS3 or CloudStorageProvider.AzureBlob))
        {
            throw new GeoprocessingValidationException(
                "Managed GPU packs require durable cloud storage (AWS S3 or Azure Blob) for the authenticated artifact broker.");
        }

        var awsTarget = activePack.Binding.Targets.FirstOrDefault(target =>
            string.Equals(target.Kind, "aws-batch", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(target.Image)
            && !string.IsNullOrWhiteSpace(target.JobDefinitionArn))
            ?? throw new GeoprocessingValidationException(
                $"Active GPU pack release '{activePack.Binding.Process}' has no bound AWS Batch target revision.");

        var definitions = _workloads is null
            ? Array.Empty<ExecutionJobDefinition>()
            : await _workloads.ListAsync(cancellationToken).ConfigureAwait(false);
        var workload = definitions.FirstOrDefault(definition =>
            definition.Kind == ExecutionJobKind.Geoprocessing
            && definition.TargetKind == BatchComputeTargetKind.AwsBatch
            && string.Equals(definition.RuntimeProfile, activePack.Pack.RuntimeProfile, StringComparison.Ordinal)
            && string.Equals(definition.ArtifactReference?.Trim(), awsTarget.Image.Trim(), StringComparison.Ordinal)
            && definition.Parameters.TryGetValue(GpProcessReleaseAdmission.AwsBatchJobDefinitionParam, out var arn)
            && string.Equals(arn?.Trim(), awsTarget.JobDefinitionArn!.Trim(), StringComparison.Ordinal))
            ?? throw new GeoprocessingValidationException(
                $"Active GPU pack release '{activePack.Binding.Process}' requires a registered AWS Batch workload "
                + $"with runtime profile '{activePack.Pack.RuntimeProfile}', pinned image, and exact job-definition revision.");

        // Server-owned release metadata (authoritative for provenance and weights broker; never caller-supplied).
        specParams[GpProcessReleaseAdmission.ReleaseProcessParam] = activePack.Binding.Process;
        specParams[GpProcessReleaseAdmission.ReleaseVersionParam] = activePack.Release.Lock.Process.Version;
        specParams[GpProcessReleaseAdmission.ReleaseLockDigestParam] = activePack.Binding.LockDigest;
        specParams[GpProcessReleaseAdmission.ReleaseBindingVersionParam] =
            activePack.Binding.BindingVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
        specParams[GpProcessReleaseAdmission.WorkerImageParam] = awsTarget.Image.Trim();
        specParams[GpProcessReleaseAdmission.AwsBatchJobDefinitionParam] = awsTarget.JobDefinitionArn!.Trim();
        GpProcessReleaseAdmission.ApplyWorkloadManifest(specParams, workload.Parameters);

        // Container env overrides — ZERO secrets and ZERO pre-signed URLs.
        if (!string.IsNullOrWhiteSpace(_customCodeOptions?.CurrentValue.ApiBaseUrl))
        {
            specParams[CustomCodeJobContract.BaseUrlEnvParam] = _customCodeOptions.CurrentValue.ApiBaseUrl;
        }
        specParams[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.SourceModeEnvName)] = "baked";
        specParams[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.RuntimeEnvName)] = activePack.Release.Lock.Process.Runtime;
        specParams[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.EntrypointEnvName)] = activePack.Release.Lock.Process.Entrypoint;
        specParams[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.OutputPrefixEnvName)] = CustomCodeJobContract.BrokerOutputPrefix(jobId);
        specParams[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.ParamsJsonEnvName)] =
            System.Text.Json.JsonSerializer.Serialize(
                stepInputs,
                CustomCodeScopeJsonContext.Default.IReadOnlyDictionaryStringString);
        if (gpuOptions.AllowedStacHosts.Length > 0)
        {
            specParams[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.AllowedStacHostsEnvName)] =
                string.Join(",", gpuOptions.AllowedStacHosts);
        }

        if (activePack.Pack.Weights is { } weights)
        {
            specParams[CustomCodeJobContract.WeightsArtifactParam] = weights.ArtifactId;
            specParams[CustomCodeJobContract.WeightsSha256Param] = weights.Sha256;
            if (!string.IsNullOrWhiteSpace(weights.ObjectKey))
            {
                specParams[CustomCodeJobContract.WeightsObjectKeyParam] = weights.ObjectKey;
            }

            specParams[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.WeightsArtifactEnvName)] = weights.ArtifactId;
            specParams[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.WeightsSha256EnvName)] = weights.Sha256;
        }

        var ownerScope = BuildOwnerScope(principal, securityContext);

        return (ownerScope, workload);
    }

    public async Task<(CustomCodeOwnerScope OwnerScope, ExecutionJobDefinition Workload, Dictionary<string, string> StampedParams)>
        PrepareBuiltInRasterGpuAsync(
            string jobId,
            System.Security.Claims.ClaimsPrincipal principal,
            JobSecurityContext securityContext,
            Honua.Core.Features.Geoprocessing.Domain.AnalysisPlanStep step,
            Honua.Core.Configuration.GpuPacksOptions gpuOptions,
            CancellationToken cancellationToken,
            int requiredContractVersion = CustomCodeJobContract.ContractVersion)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (!RasterGpuRoutingPolicy.IsImplemented(step.ProcessId))
        {
            throw new GeoprocessingValidationException(
                $"Built-in process '{step.ProcessId}' does not have an implemented GPU raster kernel.");
        }

        if (_scopedJobTokenIssuer is null)
        {
            throw new GeoprocessingValidationException(
                "Built-in GPU raster execution requires a configured scoped-job token issuer for broker authentication.");
        }

        if (_artifactStorage?.Provider is not (CloudStorageProvider.AwsS3 or CloudStorageProvider.AzureBlob))
        {
            throw new GeoprocessingValidationException(
                "Built-in GPU raster execution requires durable cloud storage (AWS S3 or Azure Blob) for the authenticated artifact broker.");
        }

        var definitions = _workloads is null
            ? Array.Empty<ExecutionJobDefinition>()
            : await _workloads.ListAsync(cancellationToken).ConfigureAwait(false);
        var workload = definitions.FirstOrDefault(definition =>
            definition.Kind == ExecutionJobKind.Geoprocessing
            && definition.TargetKind == BatchComputeTargetKind.AwsBatch
            && string.Equals(definition.RuntimeProfile, RuntimeProfiles.GpuPack, StringComparison.Ordinal)
            && definition.ContractVersion >= requiredContractVersion
            && !string.IsNullOrWhiteSpace(definition.ArtifactReference)
            && definition.ArtifactReference.Contains("@sha256:", StringComparison.Ordinal)
            && definition.Parameters.ContainsKey(GpProcessReleaseAdmission.AwsBatchJobDefinitionParam))
            ?? throw new GeoprocessingValidationException(
                requiredContractVersion > CustomCodeJobContract.ContractVersion
                    ? $"Built-in GPU raster execution with typed raster sources requires a registered AWS Batch GPU workload supporting contract version {requiredContractVersion}."
                    : "Built-in GPU raster execution requires a registered AWS Batch workload with runtime profile "
                        + "'gpu-nvidia', an immutable @sha256 worker image, and a pinned job-definition revision.");

        var stamped = new Dictionary<string, string>(StringComparer.Ordinal);
        GpProcessReleaseAdmission.ApplyWorkloadManifest(stamped, workload.Parameters);

        if (!string.IsNullOrWhiteSpace(_customCodeOptions?.CurrentValue.ApiBaseUrl))
        {
            stamped[CustomCodeJobContract.BaseUrlEnvParam] = _customCodeOptions.CurrentValue.ApiBaseUrl;
        }

        stamped[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.SourceModeEnvName)] = "baked";
        stamped[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.RuntimeEnvName)] = CustomCodeJobContract.PythonRuntime;
        stamped[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.EntrypointEnvName)] = "packs.gpu_raster_ops.tool:execute";
        stamped[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.OutputPrefixEnvName)] = CustomCodeJobContract.BrokerOutputPrefix(jobId);

        var mappedParams = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["operation"] = step.ProcessId!,
            ["device"] = "cuda",
        };
        foreach (var (key, value) in step.Inputs)
        {
            if (string.Equals(key, RasterGpuRoutingPolicy.ComputeTierParameterName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            mappedParams[key] = value;
        }

        stamped[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.ParamsJsonEnvName)] =
            System.Text.Json.JsonSerializer.Serialize(
                mappedParams,
                CustomCodeScopeJsonContext.Default.DictionaryStringString);

        if (gpuOptions.AllowedStacHosts.Length > 0)
        {
            stamped[CustomCodeJobContract.ToEnvParamKey(CustomCodeJobContract.AllowedStacHostsEnvName)] =
                string.Join(",", gpuOptions.AllowedStacHosts);
        }

        var ownerScope = BuildOwnerScope(principal, securityContext);
        return (ownerScope, workload, stamped);
    }

    private static CustomCodeOwnerScope BuildOwnerScope(
        System.Security.Claims.ClaimsPrincipal principal,
        JobSecurityContext securityContext)
    {
        var roleClaimType = securityContext.RoleClaimType ?? System.Security.Claims.ClaimTypes.Role;
        var roles = securityContext.Claims
            .Where(claim => string.Equals(claim.Type, roleClaimType, StringComparison.Ordinal))
            .Select(static claim => claim.Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return new CustomCodeOwnerScope(
            PrincipalId: securityContext.PrincipalId ?? principal.Identity?.Name ?? "unknown",
            TenantId: securityContext.TenantId,
            Roles: roles,
            Grants: [],
            DeclaredScope: [])
        {
            SubjectId = CustomCodeOwnerScopeCapture.ResolveSubjectId(principal) ?? securityContext.PrincipalId,
            PrincipalName = CustomCodeOwnerScopeCapture.ResolvePrincipalName(principal),
        };
    }

    // The callback token is revoked when submission rolls back so the credential does not outlive the job.
    public async Task TryRevokeTokenAsync(string? token)
    {
        if (string.IsNullOrEmpty(token) || _scopedJobTokenIssuer is null)
        {
            return;
        }

        try
        {
            await _scopedJobTokenIssuer.RevokeAsync(token, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentionally broad: this is the documented best-effort revocation path (see
            // the XML doc above) — a revoke failure must not fail job submission/cleanup, but
            // it is logged so an un-revoked token is diagnosable rather than silently dropped.
            GeoprocessingServiceLog.CustomCodeTokenRevokeFailed(_logger, ex);
        }
    }
}
