// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using Amazon.Runtime;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Honua.ControlPlane;

internal static class AwsBatchParameterKeys
{
    public const string JobDefinitionArn = "batch.job_definition_arn";
    public const string JobQueueArn = "batch.job_queue_arn";
    public const string Region = "batch.region";

    public const string ServiceUrl = "batch.service_url";
    public const string TimeoutSeconds = "batch.timeout_seconds";
    public const string Vcpus = "batch.vcpus";
    public const string MemoryMib = "batch.memory_mib";
    public const string GpuCount = "batch.gpu_count";
    public const string RetryAttempts = "batch.retry_attempts";
    public const string ShareIdentifier = "batch.share_identifier";

    public const string JobDefinitionArnTierPrefix = JobDefinitionArn + ".";

    public const string EphemeralGib = "batch.ephemeral_gib";

    public const string PricingModel = "batch.pricing_model";
}

// SubmitJob cannot override ephemeral storage, so each storage tier needs its own job definition.
internal static class AwsBatchJobDefinitionTierSelector
{
    internal const string DefaultTier = "s";

    private const int CeilingSmall = 20;
    private const int CeilingMedium = 50;
    private const int CeilingLarge = 100;
    private const int CeilingExtraLarge = 200;

    public static string ResolveJobDefinitionArn(IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        if (!HasTierKeys(parameters))
        {
            // No tier pool configured: fall back to the single ARN (non-tiered configs).
            if (parameters.TryGetValue(AwsBatchParameterKeys.JobDefinitionArn, out var single)
                && !string.IsNullOrWhiteSpace(single))
            {
                return single.Trim();
            }

            throw new InvalidOperationException(
                $"AWS Batch submission requires parameter '{AwsBatchParameterKeys.JobDefinitionArn}' "
                + $"or a per-tier '{AwsBatchParameterKeys.JobDefinitionArnTierPrefix}<tier>' pool.");
        }

        var ephemeralGib = ResolveEphemeralGib(parameters);
        var tier = MapEphemeralGibToTier(ephemeralGib);
        var tierKey = AwsBatchParameterKeys.JobDefinitionArnTierPrefix + tier;

        if (parameters.TryGetValue(tierKey, out var arn) && !string.IsNullOrWhiteSpace(arn))
        {
            return arn.Trim();
        }

        throw new InvalidOperationException(
            $"AWS Batch job needs the '{tier}' job-definition tier (ephemeral {ephemeralGib} GiB) "
            + $"but parameter '{tierKey}' is not configured.");
    }

    public static string MapEphemeralGibToTier(int ephemeralGib)
    {
        if (ephemeralGib <= CeilingSmall)
        {
            return "s";
        }

        if (ephemeralGib <= CeilingMedium)
        {
            return "m";
        }

        if (ephemeralGib <= CeilingLarge)
        {
            return "l";
        }

        if (ephemeralGib <= CeilingExtraLarge)
        {
            return "xl";
        }

        throw new InvalidOperationException(
            $"AWS Batch job ephemeral-storage need of {ephemeralGib} GiB exceeds the {CeilingExtraLarge} GiB "
            + "Fargate/job-definition pool ceiling (largest tier 'xl').");
    }

    private static bool HasTierKeys(IReadOnlyDictionary<string, string> parameters)
        => parameters.Any(entry =>
            entry.Key.StartsWith(AwsBatchParameterKeys.JobDefinitionArnTierPrefix, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(entry.Value));

    private static int ResolveEphemeralGib(IReadOnlyDictionary<string, string> parameters)
    {
        if (parameters.TryGetValue(AwsBatchParameterKeys.EphemeralGib, out var raw)
            && !string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0)
        {
            return parsed;
        }

        return CeilingSmall;
    }
}

internal static class AwsBatchStateMapper
{
    public const string CancelReason = ExecutionJobCancellation.ProviderReason;

    public static ExecutionJobStatus MapStatus(string? awsStatus)
    {
        if (string.IsNullOrWhiteSpace(awsStatus))
        {
            return ExecutionJobStatus.Running;
        }

        return awsStatus.Trim().ToUpperInvariant() switch
        {
            "SUBMITTED" => ExecutionJobStatus.Queued,
            "PENDING" => ExecutionJobStatus.Queued,
            "RUNNABLE" => ExecutionJobStatus.Queued,
            "STARTING" => ExecutionJobStatus.Provisioning,
            "RUNNING" => ExecutionJobStatus.Running,
            "SUCCEEDED" => ExecutionJobStatus.Succeeded,
            "FAILED" => ExecutionJobStatus.Failed,
            _ => ExecutionJobStatus.Running
        };
    }

    public static ExecutionJobStatus MapStatusWithReason(string? awsStatus, string? statusReason)
    {
        var mapped = MapStatus(awsStatus);
        if (mapped == ExecutionJobStatus.Failed && MatchesCancelReason(statusReason))
        {
            return ExecutionJobStatus.Cancelled;
        }

        return mapped;
    }

    public static bool MatchesCancelReason(string? statusReason)
        => !string.IsNullOrEmpty(statusReason)
            && statusReason.Contains(CancelReason, StringComparison.Ordinal);

    public static bool IsInFlight(string? awsStatus)
    {
        var mapped = MapStatus(awsStatus);
        return !mapped.IsTerminal();
    }

    public static bool CanCancelWithoutTerminate(string? awsStatus)
    {
        if (string.IsNullOrWhiteSpace(awsStatus))
        {
            return false;
        }

        var normalized = awsStatus.Trim().ToUpperInvariant();
        return normalized is "SUBMITTED" or "PENDING" or "RUNNABLE";
    }
}

internal sealed class AwsBatchExecutionOptions
{
    public const string SectionName = "ControlPlane:AwsBatch";

    internal const string StackTagKey = "honua:stack";

    public int CustomCodeMaxQueueWaitSeconds { get; set; } = 3600;

    // Submitted jobs are tagged with this name so IAM can scope cancel and terminate to this install.
    // Falls back to Observability:Heartbeat:StackName, which stack-based installs set.
    public string? StackName { get; set; }

    internal static void ApplyStackNameFallback(AwsBatchExecutionOptions options, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(options.StackName))
        {
            options.StackName = configuration["Observability:Heartbeat:StackName"];
        }
    }

    // Each job-definition ARN is stored as an entry value because a colon in an ARN is a configuration-path delimiter.
    public List<AwsBatchJobDefinitionContractOptions> JobDefinitions { get; set; } = [];

    public AwsBatchPricingOptions Pricing { get; set; } = new();
}

internal sealed class AwsBatchJobDefinitionContractOptions
{
    public string JobDefinition { get; set; } = string.Empty;

    public int MaxSupportedContractVersion { get; set; } = 1;
}

internal sealed partial class AwsBatchComputeBackend(
    IAwsBatchJobClient batchClient,
    IOptions<AwsBatchExecutionOptions> options,
    ILogger<AwsBatchComputeBackend> logger,
    IScopedJobTokenIssuer? scopedTokenIssuer = null) : IBatchComputeBackend, IBatchComputeSubmissionPreparer
{
    internal const string AdapterBackendName = "honua-aws-batch";

    internal const string PendingSubmissionMarkerPrefix = "aws-batch-pending:";

    // The capability stays in the stored record only. AWS Batch shows container overrides to any
    // principal allowed batch:DescribeJobs, so the job receives a single-use code instead and
    // exchanges it for the capability when it starts.
    internal const string JobTokenParameter = "env.HONUA_JOB_TOKEN";

    internal const string RedemptionCodeParameter = "env.HONUA_JOB_REDEMPTION_CODE";

    private const int MinimumAttemptDurationSeconds = 60;

    private const int HarnessToolFailedExitCode = 1;
    private const int HarnessSetupFailedExitCode = 2;

    internal static TimeSpan PendingDiscoveryGracePeriod => TimeSpan.FromMinutes(2);

    internal AwsBatchComputeBackend(
        IAwsBatchJobClient batchClient,
        ILogger<AwsBatchComputeBackend> logger)
        : this(batchClient, Options.Create(new AwsBatchExecutionOptions()), logger)
    {
    }

    private BatchComputeBackendCapabilities CreateCapabilitiesSnapshot()
    {
        var configuredMaximum = options.Value.JobDefinitions
            .Where(definition => !string.IsNullOrWhiteSpace(definition.JobDefinition))
            .Select(definition => Math.Max(1, definition.MaxSupportedContractVersion))
            .DefaultIfEmpty(1)
            .Max();
        return new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true,
            SupportsProgressPolling = true,
            SupportsRetry = true,
            SupportsLogStreaming = false,
            SupportsArtifactStaging = false,
            MaxSupportedContractVersion = Math.Max(1, configuredMaximum)
        };
    }

    internal static bool TryExtractPendingJobName(string? providerOperationId, out string jobName)
    {
        if (!string.IsNullOrWhiteSpace(providerOperationId)
            && providerOperationId.StartsWith(PendingSubmissionMarkerPrefix, StringComparison.Ordinal))
        {
            jobName = providerOperationId[PendingSubmissionMarkerPrefix.Length..];
            return !string.IsNullOrWhiteSpace(jobName);
        }

        jobName = string.Empty;
        return false;
    }

    internal static bool TryDeriveOrphanedSubmissionName(ExecutionJobRecord job, out string jobName)
    {
        if (!string.IsNullOrWhiteSpace(job.ProviderOperationId))
        {
            jobName = string.Empty;
            return false;
        }

        // The initial pre-submission state is Status=Queued with AttemptCount=0. Anything
        // else means StartAsync ran at least once: Status was advanced to Provisioning
        // before the first call, or AttemptCount was incremented after a prior success.
        if (job.Status == ExecutionJobStatus.Queued && job.AttemptCount == 0)
        {
            jobName = string.Empty;
            return false;
        }

        jobName = BuildJobName(job.OperationId, job.AttemptCount);
        return true;
    }

    // A cancelled provider call does not prove the job stopped, but the caller's own cancellation still has to propagate.
    private static bool IsProviderRequestException(Exception ex, CancellationToken cancellationToken)
        => ex is AmazonServiceException or AmazonClientException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private static bool IsSubmissionOutcomeUncertain(Exception ex)
    {
        if (ex is OperationCanceledException)
        {
            // The request may have reached Batch before its response was interrupted.
            // The catch filter excludes controller cancellation; discover this submission
            // by its original name instead of failing or repeating a non-idempotent call.
            return true;
        }

        // AmazonClientException (credential resolution, DNS, socket) never reached AWS —
        // the SubmitJob call did not get far enough to be rejected, so the outcome is
        // ambiguous by definition. In AWS SDK v4 AmazonClientException and
        // AmazonServiceException are sibling types rooted at Exception, so the check
        // here is exclusive.
        if (ex is AmazonClientException)
        {
            return true;
        }

        if (ex is not AmazonServiceException serviceEx)
        {
            return false;
        }

        // A zero-valued StatusCode means no HTTP response reached the SDK. 408/429/5xx
        // mean the provider may still have accepted the SubmitJob call despite returning
        // an error — treat as ambiguous and defer to the reconciler instead of stamping
        // the durable record terminal Failed.
        if ((int)serviceEx.StatusCode == 0)
        {
            return true;
        }

        return serviceEx.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || (int)serviceEx.StatusCode >= 500;
    }

    public string BackendName => AdapterBackendName;

    public BatchComputeTargetKind TargetKind => BatchComputeTargetKind.AwsBatch;

    public Task<BatchComputeBackendCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(CreateCapabilitiesSnapshot());

    public async Task<IReadOnlyDictionary<string, string>?> PrepareSubmissionAsync(ExecutionJobRecord job, CancellationToken cancellationToken)
    {
        var isGpuProfile = string.Equals(job.Spec.RuntimeProfile, RuntimeProfiles.GpuPack, StringComparison.Ordinal);
        if (job.Audit.CustomCodeOwnerScope is not { } owner)
        {
            if (isGpuProfile)
            {
                throw new InvalidOperationException(
                    "Managed GPU pack execution requires a server-prepared capability owner scope.");
            }

            return null;
        }
        if (scopedTokenIssuer is null)
        {
            throw new InvalidOperationException("Custom-code artifact capability issuer is unavailable.");
        }
        var queueWait = CustomCodeRunWindow.RequireSeconds(options.Value.CustomCodeMaxQueueWaitSeconds, "queue wait");
        var runSeconds = CustomCodeRunWindow.RequireSeconds(
            TryParseInt(job.Spec.Parameters, AwsBatchParameterKeys.TimeoutSeconds) ?? CustomCodeRunWindow.DefaultRunSeconds,
            AwsBatchParameterKeys.TimeoutSeconds);
        var startDeadline = DateTimeOffset.UtcNow.AddSeconds(queueWait);
        var attempt = checked(job.AttemptCount + 1);
        var issuance = await scopedTokenIssuer.IssueAsync(new ScopedJobTokenRequest(
            owner.PrincipalId, owner.TenantId, owner.Roles, owner.Grants,
            job.OperationId, owner.DeclaredScope,
            startDeadline.AddSeconds(runSeconds).AddMinutes(5))
        {
            Attempt = attempt,
            SubjectId = owner.SubjectId,
            PrincipalName = owner.PrincipalName,
        }, cancellationToken).ConfigureAwait(false);
        var prepared = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [JobTokenParameter] = issuance.Token,
            [RedemptionCodeParameter] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            ["env.HONUA_JOB_ID"] = job.OperationId,
            ["env.HONUA_JOB_ATTEMPT"] = attempt.ToString(CultureInfo.InvariantCulture),
            ["env.HONUA_JOB_START_DEADLINE"] = startDeadline.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
        };
        // The harness copies these onto every journal record. Ingestion still trusts the
        // admitted job, not the journal, so a tool cannot forge the stored identity.
        if (JobEventIdentity.TryNormalizeCorrelation(job.Audit.CorrelationId, out var correlation))
        {
            prepared[JobEventIdentity.CorrelationParameter] = correlation;
        }

        if (JobEventIdentity.TryNormalizeTraceParent(job.Audit.TraceParent, out var traceParent, out var traceId))
        {
            prepared[JobEventIdentity.TraceParentParameter] = traceParent;
            if (!job.Spec.Parameters.ContainsKey(JobEventIdentity.TraceIdParameter))
            {
                prepared[JobEventIdentity.TraceIdParameter] = traceId;
            }
        }

        return prepared;
    }

    public async Task OnPreparationCommittedAsync(ExecutionJobRecord previous, ExecutionJobRecord prepared, CancellationToken cancellationToken)
    {
        if (previous.Audit.CustomCodeOwnerScope is not null && scopedTokenIssuer is not null &&
            previous.Spec.Parameters.TryGetValue(JobTokenParameter, out var oldToken) &&
            prepared.Spec.Parameters.TryGetValue(JobTokenParameter, out var newToken) &&
            !string.Equals(oldToken, newToken, StringComparison.Ordinal))
        {
            // Never revoke before the preparation CAS: a stale dispatcher must not revoke
            // another live attempt. Callback handlers also compare the durable current token,
            // covering a process crash between this CAS and the cache revocation below.
            await scopedTokenIssuer.RevokeAsync(oldToken, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task OnPreparationDiscardedAsync(ExecutionJobRecord job, IReadOnlyDictionary<string, string>? prepared, CancellationToken cancellationToken)
    {
        if (job.Audit.CustomCodeOwnerScope is not null && scopedTokenIssuer is not null &&
            prepared is not null &&
            prepared.TryGetValue(JobTokenParameter, out var token) &&
            !string.IsNullOrWhiteSpace(token))
        {
            await scopedTokenIssuer.RevokeAsync(token, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<BatchComputeSubmissionResult> StartAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        cancellationToken.ThrowIfCancellationRequested();

        var parameters = job.Spec.Parameters;
        // Select the job-definition tier from the honua-iac pool by the job's ephemeral-storage
        // need; falls back to the single batch.job_definition_arn for non-tiered
        // configs. vCPU/memory/timeout/retry stay SubmitJob overrides below.
        var jobDefinition = AwsBatchJobDefinitionTierSelector.ResolveJobDefinitionArn(parameters);
        var jobDefinitionContractVersion = ResolveJobDefinitionMaxSupportedContractVersion(jobDefinition);
        if (job.Spec.ContractVersion > jobDefinitionContractVersion)
        {
            return new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Failed,
                Message = $"AWS Batch job definition '{jobDefinition}' supports execution contract version "
                    + $"{jobDefinitionContractVersion}, but the job requires version {job.Spec.ContractVersion}."
            };
        }

        var jobQueue = GetRequiredParameter(parameters, AwsBatchParameterKeys.JobQueueArn);
        var region = GetOptionalParameter(parameters, AwsBatchParameterKeys.Region);
        var serviceUrl = GetServiceUrl(parameters);

        Dictionary<string, string>? resolvedParameters = null;
        var environmentOverrides = BuildEnvironmentOverrides(job);
        if (job.Audit.CustomCodeOwnerScope is not null)
        {
            var expectedAttempt = checked(job.AttemptCount + 1).ToString(CultureInfo.InvariantCulture);
            if (!parameters.TryGetValue(JobTokenParameter, out var token) || string.IsNullOrWhiteSpace(token) ||
                !parameters.TryGetValue(RedemptionCodeParameter, out var code) || string.IsNullOrWhiteSpace(code) ||
                !parameters.TryGetValue("env.HONUA_JOB_ATTEMPT", out var attempt) || attempt != expectedAttempt ||
                !parameters.TryGetValue("env.HONUA_JOB_ID", out var jobId) || jobId != job.OperationId)
            {
                return new BatchComputeSubmissionResult { Status = ExecutionJobStatus.Failed, Message = "Custom-code attempt capability was not durably prepared before dispatch." };
            }
            resolvedParameters = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [JobTokenParameter] = token,
                ["env.HONUA_JOB_ID"] = jobId,
                ["env.HONUA_JOB_ATTEMPT"] = attempt
            };
        }

        var isGpuProfile = string.Equals(job.Spec.RuntimeProfile, RuntimeProfiles.GpuPack, StringComparison.Ordinal);
        if (isGpuProfile && job.Audit.CustomCodeOwnerScope is null)
        {
            return new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Failed,
                Message = "Managed GPU pack execution requires a server-prepared capability owner scope and cannot fall back to unisolated Batch execution."
            };
        }

        var isManagedGpuPack = isGpuProfile && job.Audit.CustomCodeOwnerScope is not null;
        var isolationMode = isManagedGpuPack
            ? BatchIsolationMode.CredentialFreeManagedGpu
            : (job.Audit.CustomCodeOwnerScope is not null
                ? BatchIsolationMode.CredentialFreeFargate
                : BatchIsolationMode.None);
        var gpuCount = TryParseInt(parameters, AwsBatchParameterKeys.GpuCount);
        var retryAttempts = isManagedGpuPack || job.Audit.CustomCodeOwnerScope is not null
            ? 1
            : TryParseInt(parameters, AwsBatchParameterKeys.RetryAttempts);

        var jobName = BuildJobName(job.OperationId, job.AttemptCount);
        var submission = new AwsBatchJobSubmission
        {
            JobName = jobName,
            JobDefinition = jobDefinition,
            JobQueue = jobQueue,
            EnvironmentOverrides = environmentOverrides,
            RequireCredentialFreeCustomCode = job.Audit.CustomCodeOwnerScope is not null,
            IsolationMode = isolationMode,
            ExpectedCustomCodeImage = job.Spec.Artifact,
            ExpectedGpuCount = isManagedGpuPack ? gpuCount : null,
            Vcpus = TryParseInt(parameters, AwsBatchParameterKeys.Vcpus),
            MemoryMib = TryParseInt(parameters, AwsBatchParameterKeys.MemoryMib),
            GpuCount = gpuCount,
            AttemptDurationSeconds = TryParseInt(parameters, AwsBatchParameterKeys.TimeoutSeconds) ?? AttemptDurationFor(job),
            RetryAttempts = retryAttempts,
            ShareIdentifier = GetOptionalParameter(parameters, AwsBatchParameterKeys.ShareIdentifier),
            Tags = BuildStackTags(job.OperationId)
        };

        try
        {
            var result = await batchClient.SubmitJobAsync(submission, region, serviceUrl, cancellationToken).ConfigureAwait(false);
            Log.BatchJobSubmitted(logger, job.OperationId, result.JobId, jobQueue, jobDefinition);
            ControlPlaneTelemetry.RecordExecutionSubmission(job);

            return new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Queued,
                ProviderOperationId = result.JobId,
                ResolvedParameters = resolvedParameters,
                Message = $"Submitted AWS Batch job '{result.JobName}' ({result.JobId}) to queue '{jobQueue}'.",
                BatchTelemetry = AwsBatchRasterTelemetry.ForSubmission(job, options.Value, RasterBatchJobStatus.Submitted),
            };
        }
        catch (InvalidOperationException) when (job.Audit.CustomCodeOwnerScope is not null)
        {
            if (resolvedParameters is not null && scopedTokenIssuer is not null)
            {
                await scopedTokenIssuer.RevokeAsync(resolvedParameters[JobTokenParameter], CancellationToken.None).ConfigureAwait(false);
            }
            return new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Failed,
                Message = isManagedGpuPack
                    ? "Managed GPU pack provider definition does not satisfy the credential-free managed GPU boundary."
                    : "Custom-code provider definition does not satisfy the credential-free Fargate boundary."
            };
        }
        catch (Exception ex) when (IsProviderRequestException(ex, cancellationToken) && IsSubmissionOutcomeUncertain(ex))
        {
            // Transport-ambiguous submit (5xx/429/408/credential/network): AWS Batch may
            // have accepted the job even though we never got a response. Preserve the
            // deterministic JobName as a discovery key under the pending marker so the
            // reconciler can verify acceptance via ListJobs on the next cycle instead of
            // stamping the durable record terminal Failed.
            Log.BatchJobSubmissionUncertain(logger, job.OperationId, jobName, ProviderError(ex));

            return new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Queued,
                ProviderOperationId = PendingSubmissionMarkerPrefix + jobName,
                ResolvedParameters = resolvedParameters,
                Message = "AWS Batch submission outcome is uncertain. Reconciliation will verify whether the provider accepted the job."
            };
        }
        catch (AmazonServiceException ex)
        {
            // Definite provider rejection (4xx with a real status code): fail fast so
            // operators get an actionable message instead of the job getting stuck in
            // Queued retries. Pure AmazonClientException (identity/transport) is always
            // uncertain and takes the branch above, so only resolved service-level
            // rejections reach this catch.
            Log.BatchJobSubmissionFailed(logger, job.OperationId, jobName, ProviderError(ex));
            if (resolvedParameters is not null && scopedTokenIssuer is not null)
            {
                await scopedTokenIssuer.RevokeAsync(resolvedParameters[JobTokenParameter], CancellationToken.None).ConfigureAwait(false);
            }

            return new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Failed,
                ProviderOperationId = null,
                Message = "AWS Batch rejected job submission.",
                BatchTelemetry = AwsBatchRasterTelemetry.ForSubmission(job, options.Value, RasterBatchJobStatus.Failed),
            };
        }
    }

    private int ResolveJobDefinitionMaxSupportedContractVersion(string jobDefinition)
    {
        return options.Value.JobDefinitions
            .Where(definition => string.Equals(
                definition.JobDefinition,
                jobDefinition,
                StringComparison.Ordinal))
            .Select(definition => Math.Max(1, definition.MaxSupportedContractVersion))
            .DefaultIfEmpty(1)
            .Max();
    }

    // Without an explicit timeout the attempt may run as long as the job's own time limit, rather than
    // the job definition's, which can be shorter. AWS Batch accepts no attempt limit under 60 seconds.
    internal static int? AttemptDurationFor(ExecutionJobRecord job)
        => job.TimeoutPolicy is { } timeout
            ? Math.Max(MinimumAttemptDurationSeconds, (int)Math.Ceiling(timeout.MaxDuration.TotalSeconds))
            : null;

    public async Task<BatchComputeObservation> ObserveAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        cancellationToken.ThrowIfCancellationRequested();

        var providerId = job.ProviderOperationId;
        var region = GetOptionalParameter(job.Spec.Parameters, AwsBatchParameterKeys.Region);
        if (RefusedServiceUrl(job.Spec.Parameters) is { } refusal)
        {
            // No provider call can be made, so finalize instead of faulting every reconcile poll.
            return RefusedEndpointObservation(providerId, ExecutionJobStatus.Failed, refusal);
        }

        var serviceUrl = GetOptionalParameter(job.Spec.Parameters, AwsBatchParameterKeys.ServiceUrl);

        if (string.IsNullOrWhiteSpace(providerId))
        {
            // A record that already crossed the remote-start boundary but lost its provider
            // id (crash or CAS conflict on the post-start write) must not be treated as
            // "not submitted". Recover ownership by running the deterministic per-attempt
            // name through the pending-discovery path: ListJobsByName will bind to the
            // real AWS Batch job if the provider accepted the submission.
            if (TryDeriveOrphanedSubmissionName(job, out var orphanedJobName))
            {
                return await ObservePendingDiscoveryAsync(job, orphanedJobName, region, serviceUrl, cancellationToken).ConfigureAwait(false);
            }

            return new BatchComputeObservation
            {
                Status = job.Status,
                Message = "AWS Batch job has not been submitted yet."
            };
        }

        if (TryExtractPendingJobName(providerId, out var pendingJobName))
        {
            return await ObservePendingDiscoveryAsync(job, pendingJobName, region, serviceUrl, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var state = await batchClient.DescribeJobAsync(providerId, region, serviceUrl, cancellationToken).ConfigureAwait(false);
            if (state == null)
            {
                Log.BatchJobNotFound(logger, job.OperationId, providerId);
                return new BatchComputeObservation
                {
                    Status = ExecutionJobStatus.Failed,
                    ProviderOperationId = providerId,
                    Message = $"AWS Batch job '{providerId}' was not found."
                };
            }

            if (await EnforceCustomCodeQueueDeadlineAsync(job, state, region, serviceUrl, cancellationToken).ConfigureAwait(false))
            {
                // Keep observing until the provider confirms termination.
                return new BatchComputeObservation
                {
                    Status = job.Status,
                    ProviderOperationId = state.JobId,
                    Message = "Custom-code queue-wait deadline exceeded; cancelling provider execution."
                };
            }
            var mapped = AwsBatchStateMapper.MapStatusWithReason(state.Status, state.StatusReason);
            var message = BuildObservationMessage(state);
            Log.BatchJobObserved(logger, job.OperationId, providerId, state.Status ?? "UNKNOWN", mapped.ToString());

            return new BatchComputeObservation
            {
                Status = mapped,
                IsRetryable = !IsHarnessReportedFailure(job, state),
                ProviderOperationId = providerId,
                Message = message,
                BatchTelemetry = ObserveBatchTelemetry(job, state, mapped),
            };
        }
        catch (Exception ex) when (IsProviderRequestException(ex, cancellationToken))
        {
            // Preserve durable state on provider/transport/auth failures, covering both
            // AmazonServiceException (HTTP-level errors) and AmazonClientException
            // (credential resolution, DNS, socket). Those are sibling types in AWS SDK
            // v4, so both must be caught here; if either threw through, the reconciler's
            // generic catch would stamp the record terminal Failed even though the AWS
            // Batch job could still be running.
            Log.BatchJobObservationFailed(logger, job.OperationId, providerId, ProviderError(ex));
            return new BatchComputeObservation
            {
                Status = job.Status,
                ProviderOperationId = providerId,
                PercentComplete = job.PercentComplete,
                Message = "AWS Batch observation failed."
            };
        }
    }

    private async Task<bool> EnforceCustomCodeQueueDeadlineAsync(ExecutionJobRecord job, AwsBatchJobState state,
        string? region, string? serviceUrl, CancellationToken cancellationToken)
    {
        if (job.Audit.CustomCodeOwnerScope is null || state.Status is not ("SUBMITTED" or "PENDING" or "RUNNABLE" or "STARTING") ||
            !job.Spec.Parameters.TryGetValue("env.HONUA_JOB_START_DEADLINE", out var raw) ||
            !long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var deadline) ||
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() <= deadline)
        {
            return false;
        }
        const string reason = "Custom-code queue-wait deadline exceeded.";
        if (AwsBatchStateMapper.CanCancelWithoutTerminate(state.Status))
        {
            await batchClient.CancelJobAsync(state.JobId, reason, region, serviceUrl, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await batchClient.TerminateJobAsync(state.JobId, reason, region, serviceUrl, cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    private async Task<BatchComputeObservation> ObservePendingDiscoveryAsync(
        ExecutionJobRecord job,
        string pendingJobName,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default)
    {
        var jobQueue = GetOptionalParameter(job.Spec.Parameters, AwsBatchParameterKeys.JobQueueArn);
        if (string.IsNullOrWhiteSpace(jobQueue))
        {
            // Discovery requires the queue ARN; without it we cannot disambiguate. Leave the
            // record nonterminal so an operator can repair the workload definition.
            return new BatchComputeObservation
            {
                Status = job.Status,
                ProviderOperationId = job.ProviderOperationId,
                PercentComplete = job.PercentComplete,
                Message = $"AWS Batch submission outcome for '{pendingJobName}' cannot be verified without a job queue."
            };
        }

        try
        {
            var matches = await batchClient
                .ListJobsByNameAsync(jobQueue, pendingJobName, region, serviceUrl, cancellationToken)
                .ConfigureAwait(false);
            if (matches.Count == 0)
            {
                if (HasPendingDiscoveryExpired(job))
                {
                    // Past the bounded verification window the provider never acknowledged
                    // the submission: transition to a terminal state so the job stops
                    // polling indefinitely. Mirror Azure Batch's missing-registration rule
                    // (Cancelled when the durable record already carries a cancel signal,
                    // Failed otherwise).
                    return job.CancellationRequestedAt.HasValue
                        ? new BatchComputeObservation
                        {
                            Status = ExecutionJobStatus.Cancelled,
                            ProviderOperationId = job.ProviderOperationId,
                            PercentComplete = 100,
                            Message = $"AWS Batch submission for '{pendingJobName}' never registered with the provider before cancellation completed."
                        }
                        : new BatchComputeObservation
                        {
                            Status = ExecutionJobStatus.Failed,
                            ProviderOperationId = job.ProviderOperationId,
                            PercentComplete = 100,
                            Message = $"AWS Batch submission for '{pendingJobName}' did not register with the provider within the verification window."
                        };
                }

                return new BatchComputeObservation
                {
                    Status = job.Status,
                    ProviderOperationId = job.ProviderOperationId,
                    PercentComplete = job.PercentComplete,
                    Message = $"AWS Batch submission outcome for '{pendingJobName}' is still being verified; the provider has not yet acknowledged the job."
                };
            }

            var summary = matches[0];
            if (await EnforceCustomCodeQueueDeadlineAsync(job, summary, region, serviceUrl, cancellationToken).ConfigureAwait(false))
            {
                // Keep observing until the provider confirms termination.
                return new BatchComputeObservation
                {
                    Status = job.Status,
                    ProviderOperationId = summary.JobId,
                    Message = "Custom-code queue-wait deadline exceeded; cancelling provider execution."
                };
            }
            var mapped = AwsBatchStateMapper.MapStatusWithReason(summary.Status, summary.StatusReason);
            Log.BatchJobDiscoveryResolved(
                logger,
                job.OperationId,
                pendingJobName,
                summary.JobId,
                summary.Status ?? "UNKNOWN");

            return new BatchComputeObservation
            {
                Status = mapped,
                IsRetryable = !IsHarnessReportedFailure(job, summary),
                ProviderOperationId = summary.JobId,
                RecoveredAttemptCount = string.IsNullOrWhiteSpace(job.ProviderOperationId)
                    && job.Audit.CustomCodeOwnerScope is not null
                    && job.Spec.Parameters.TryGetValue("env.HONUA_JOB_ATTEMPT", out var preparedAttempt)
                    && int.TryParse(preparedAttempt, NumberStyles.None, CultureInfo.InvariantCulture, out var recoveredAttempt)
                    && recoveredAttempt == job.AttemptCount + 1 ? recoveredAttempt : null,
                Message = $"Discovered AWS Batch job '{summary.JobId}' by name '{pendingJobName}' in state {summary.Status ?? "UNKNOWN"}.",
                BatchTelemetry = ObserveBatchTelemetry(job, summary, mapped),
            };
        }
        catch (Exception ex) when (IsProviderRequestException(ex, cancellationToken))
        {
            Log.BatchJobObservationFailed(logger, job.OperationId, pendingJobName, ProviderError(ex));
            return new BatchComputeObservation
            {
                Status = job.Status,
                ProviderOperationId = job.ProviderOperationId,
                PercentComplete = job.PercentComplete,
                Message = "AWS Batch discovery failed for a pending job."
            };
        }
    }

    private RasterBatchCostMetadata? ObserveBatchTelemetry(
        ExecutionJobRecord job,
        AwsBatchJobState state,
        ExecutionJobStatus mappedStatus) => AwsBatchRasterTelemetry.ForObservation(new AwsBatchObservationTelemetryInput
        {
            Job = job,
            State = state,
            MappedStatus = mappedStatus,
            Options = options.Value,
            ObservedAt = DateTimeOffset.UtcNow,
        });

    private static bool HasPendingDiscoveryExpired(ExecutionJobRecord job)
    {
        // Grace window is measured from the durable record's last observable change.
        // The reconciler's no-op merge preserves UpdatedAt when an observation returns
        // unchanged fields, so repeated "still verifying" ticks do not reset the window.
        return DateTimeOffset.UtcNow - job.UpdatedAt >= PendingDiscoveryGracePeriod;
    }

    public async Task<BatchComputeObservation> CancelAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        cancellationToken.ThrowIfCancellationRequested();

        var providerId = job.ProviderOperationId;
        var region = GetOptionalParameter(job.Spec.Parameters, AwsBatchParameterKeys.Region);
        if (RefusedServiceUrl(job.Spec.Parameters) is { } refusal)
        {
            // No provider call can be made, so finalize instead of faulting every reconcile poll.
            return RefusedEndpointObservation(providerId, ExecutionJobStatus.Cancelled, refusal);
        }

        var serviceUrl = GetOptionalParameter(job.Spec.Parameters, AwsBatchParameterKeys.ServiceUrl);

        if (string.IsNullOrWhiteSpace(providerId))
        {
            // A record that already crossed the remote-start boundary but lost its provider
            // id (crash or CAS conflict on the post-start write) must not be treated as
            // "cancelled before submission" — that would orphan an accepted AWS Batch job.
            // Route through the discovery cancel path using the deterministic per-attempt
            // name so ListJobsByName can rediscover and cancel the real provider job.
            if (TryDeriveOrphanedSubmissionName(job, out var orphanedJobName))
            {
                return await CancelPendingDiscoveryAsync(job, orphanedJobName, region, serviceUrl, cancellationToken).ConfigureAwait(false);
            }

            return new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Cancelled,
                Message = "AWS Batch job was cancelled before submission."
            };
        }

        if (TryExtractPendingJobName(providerId, out var pendingJobName))
        {
            return await CancelPendingDiscoveryAsync(job, pendingJobName, region, serviceUrl, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var state = await batchClient.DescribeJobAsync(providerId, region, serviceUrl, cancellationToken).ConfigureAwait(false);
            if (state == null)
            {
                return new BatchComputeObservation
                {
                    Status = ExecutionJobStatus.Cancelled,
                    ProviderOperationId = providerId,
                    Message = $"AWS Batch job '{providerId}' was not found; treating as cancelled."
                };
            }

            var currentMapped = AwsBatchStateMapper.MapStatusWithReason(state.Status, state.StatusReason);
            if (currentMapped.IsTerminal())
            {
                return new BatchComputeObservation
                {
                    Status = currentMapped,
                    ProviderOperationId = providerId,
                    Message = BuildObservationMessage(state),
                    BatchTelemetry = ObserveBatchTelemetry(job, state, currentMapped),
                };
            }

            if (AwsBatchStateMapper.CanCancelWithoutTerminate(state.Status))
            {
                await batchClient.CancelJobAsync(providerId, AwsBatchStateMapper.CancelReason, region, serviceUrl, cancellationToken).ConfigureAwait(false);
                Log.BatchJobCancelled(logger, job.OperationId, providerId, state.Status!);
            }
            else
            {
                await batchClient.TerminateJobAsync(providerId, AwsBatchStateMapper.CancelReason, region, serviceUrl, cancellationToken).ConfigureAwait(false);
                Log.BatchJobTerminated(logger, job.OperationId, providerId, state.Status ?? "UNKNOWN");
            }

            // Re-observe so we only report terminal Cancelled once AWS has actually reached a
            // terminal state. If AWS has not yet transitioned (e.g. TerminateJob is still propagating
            // SIGTERM), surface the current non-terminal state so the reconciler keeps polling.
            var postCancelState = await batchClient.DescribeJobAsync(providerId, region, serviceUrl, cancellationToken).ConfigureAwait(false);
            if (postCancelState == null)
            {
                return new BatchComputeObservation
                {
                    Status = ExecutionJobStatus.Cancelled,
                    ProviderOperationId = providerId,
                    Message = $"AWS Batch job '{providerId}' disappeared after cancellation; treating as cancelled."
                };
            }

            var postMapped = AwsBatchStateMapper.MapStatusWithReason(postCancelState.Status, postCancelState.StatusReason);
            var message = postMapped.IsTerminal()
                ? $"AWS Batch job '{providerId}' reached {postCancelState.Status ?? "UNKNOWN"} after cancellation from state {state.Status ?? "UNKNOWN"}."
                : $"AWS Batch job '{providerId}' cancellation requested from state {state.Status ?? "UNKNOWN"}; provider still at {postCancelState.Status ?? "UNKNOWN"}.";

            return new BatchComputeObservation
            {
                Status = postMapped,
                ProviderOperationId = providerId,
                Message = message,
                BatchTelemetry = ObserveBatchTelemetry(job, postCancelState, postMapped),
            };
        }
        catch (Exception ex) when (IsProviderRequestException(ex, cancellationToken))
        {
            // Preserve durable state on provider/transport/auth failures, covering both
            // AmazonServiceException (HTTP-level errors) and AmazonClientException
            // (credential resolution, DNS, socket). Without this catch, a transient AWS
            // SDK blip during a user cancel would surface as an unhandled 500 to the
            // caller and stamp the durable record terminal Failed via the reconciler's
            // generic catch.
            Log.BatchJobCancellationFailed(logger, job.OperationId, providerId, ProviderError(ex));
            return new BatchComputeObservation
            {
                Status = job.Status,
                ProviderOperationId = providerId,
                PercentComplete = job.PercentComplete,
                Message = "AWS Batch cancellation failed."
            };
        }
    }

    private async Task<BatchComputeObservation> CancelPendingDiscoveryAsync(
        ExecutionJobRecord job,
        string pendingJobName,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default)
    {
        var jobQueue = GetOptionalParameter(job.Spec.Parameters, AwsBatchParameterKeys.JobQueueArn);
        if (string.IsNullOrWhiteSpace(jobQueue))
        {
            // Without a queue we cannot discover the pending job. Treat as cancelled-before-
            // submission rather than escalating to Failed: the caller is asking us to cancel
            // and we never confirmed provider ownership.
            return new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Cancelled,
                ProviderOperationId = job.ProviderOperationId,
                Message = $"AWS Batch job '{pendingJobName}' has no queue for discovery; treating cancellation as completed."
            };
        }

        try
        {
            var matches = await batchClient
                .ListJobsByNameAsync(jobQueue, pendingJobName, region, serviceUrl, cancellationToken)
                .ConfigureAwait(false);
            if (matches.Count == 0)
            {
                if (HasPendingDiscoveryExpired(job))
                {
                    // After the bounded verification window the provider never acknowledged
                    // the submission: treat the cancel as completed. Terminalizing earlier
                    // would risk orphaning a real AWS Batch job that surfaces after the
                    // first empty ListJobsByName result — the uncertain-submit path keeps
                    // the record active precisely because AWS may still accept the job.
                    return new BatchComputeObservation
                    {
                        Status = ExecutionJobStatus.Cancelled,
                        ProviderOperationId = job.ProviderOperationId,
                        PercentComplete = 100,
                        Message = $"AWS Batch submission for '{pendingJobName}' never registered with the provider before cancellation completed."
                    };
                }

                // Within the grace window keep the record non-terminal. The durable
                // CancellationRequestedAt signal is already set, so the reconciler will
                // keep calling us; we terminalize only once we can confirm AWS never
                // accepted the submission or a concrete provider job is discovered and
                // cancelled via the normal path.
                return new BatchComputeObservation
                {
                    Status = job.Status,
                    ProviderOperationId = job.ProviderOperationId,
                    PercentComplete = job.PercentComplete,
                    Message = $"AWS Batch submission for '{pendingJobName}' is still being verified before cancellation completes."
                };
            }

            var summary = matches[0];
            Log.BatchJobDiscoveryResolved(
                logger,
                job.OperationId,
                pendingJobName,
                summary.JobId,
                summary.Status ?? "UNKNOWN");

            // Re-enter the normal cancel path now that we have a concrete provider id. The
            // hydrated record drops the pending marker so the recursive call takes the
            // DescribeJob/CancelJob/TerminateJob branch.
            var hydrated = job with { ProviderOperationId = summary.JobId };
            return await CancelAsync(hydrated, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsProviderRequestException(ex, cancellationToken))
        {
            Log.BatchJobCancellationFailed(logger, job.OperationId, pendingJobName, ProviderError(ex));
            return new BatchComputeObservation
            {
                Status = job.Status,
                ProviderOperationId = job.ProviderOperationId,
                PercentComplete = job.PercentComplete,
                Message = "AWS Batch discovery failed during cancellation for a pending job."
            };
        }
    }

    // An install whose IAM policy requires the tag on SubmitJob refuses an untagged submit itself.
    private Dictionary<string, string> BuildStackTags(string operationId)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(options.Value.StackName))
        {
            Log.BatchJobSubmittedWithoutStackTag(logger, operationId);
        }
        else
        {
            tags[AwsBatchExecutionOptions.StackTagKey] = options.Value.StackName.Trim();
        }

        return tags;
    }

    internal static string BuildJobName(string operationId, int attemptCount)
    {
        // AWS Batch job names are 1-128 chars, [A-Za-z0-9_-]. Embed a per-attempt
        // suffix so retry resubmissions use a distinct provider name; otherwise the
        // pending-marker ListJobsByName discovery path could bind to an earlier
        // attempt that still exists at AWS under the same operation id. AWS ListJobs
        // documents JOB_NAME returns matching jobs rather than a unique id:
        // https://docs.aws.amazon.com/batch/latest/APIReference/API_ListJobs.html.
        var suffix = "-a" + attemptCount.ToString(CultureInfo.InvariantCulture);
        var bodyBudget = Math.Max(1, 128 - suffix.Length);

        var span = operationId.AsSpan();
        var bodyLen = Math.Min(span.Length, bodyBudget);
        var body = new char[bodyLen];
        var index = 0;
        for (var i = 0; i < bodyLen; i++)
        {
            var ch = span[i];
            body[index++] = char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '-';
        }

        var head = index == 0 ? "honua-job" : new string(body, 0, index);
        return head + suffix;
    }

    private static List<AwsBatchEnvironmentOverride> BuildEnvironmentOverrides(ExecutionJobRecord job)
    {
        var overrides = new List<AwsBatchEnvironmentOverride>();
        foreach (var entry in job.Spec.Parameters)
        {
            if (entry.Key.StartsWith("batch.", StringComparison.Ordinal)
                || !entry.Key.StartsWith("env.", StringComparison.Ordinal)
                || string.Equals(entry.Key, JobTokenParameter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var name = entry.Key["env.".Length..];

            // Never let a workload passthrough shadow a launch variable (operation id, kind, attempt,
            // contract version) or job token: the worker-mode switch and its claim fence read them.
            if (string.IsNullOrWhiteSpace(name)
                || ExecutionWorkerLaunchEnvironment.IsReserved(name)
                || string.Equals(name, "HONUA_JOB_TOKEN", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            overrides.Add(new(name, entry.Value ?? string.Empty));
        }

        // The launch contract (HONUA_OPERATION_ID, kind, attempt, and the serving-to-worker contract
        // version of ADR-0060 #3b) is stamped AFTER the passthrough. StartAsync receives the record
        // before the submission is counted, so this launch runs attempt AttemptCount + 1.
        foreach (var variable in ExecutionWorkerLaunchEnvironment.Build(job, job.AttemptCount + 1))
        {
            overrides.Add(new(variable.Key, variable.Value));
        }

        return overrides;
    }

    // A lost or reclaimed host leaves no exit code or a signal code. Exit codes 1 and 2 are the
    // worker harness's own verdicts, so they are final only on the brokered harness lane.
    private static bool IsHarnessReportedFailure(ExecutionJobRecord job, AwsBatchJobState state)
        => job.Audit.CustomCodeOwnerScope is not null
            && RuntimeProfiles.UsesBrokeredLane(job.Spec.RuntimeProfile)
            && state.ExitCode is HarnessToolFailedExitCode or HarnessSetupFailedExitCode;

    internal static string BuildObservationMessage(AwsBatchJobState state)
    {
        var baseMessage = $"AWS Batch job '{state.JobId}' status={state.Status ?? "UNKNOWN"}";
        var hasStatusReason = !string.IsNullOrWhiteSpace(state.StatusReason);
        var hasContainerReason = !string.IsNullOrWhiteSpace(state.ContainerReason)
            && (!hasStatusReason || !string.Equals(state.ContainerReason, state.StatusReason, StringComparison.Ordinal));
        var message = (hasStatusReason, hasContainerReason) switch
        {
            (true, true) => $"{baseMessage}: {state.StatusReason} (container: {state.ContainerReason})",
            (true, false) => $"{baseMessage}: {state.StatusReason}",
            (false, true) => $"{baseMessage} (container: {state.ContainerReason})",
            _ => baseMessage,
        };
        return string.Equals(state.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
            ? AppendFailureDetails(message, state)
            : message;
    }

    private static string AppendFailureDetails(string message, AwsBatchJobState state)
    {
        var details = new List<string>(2);
        if (state.ExitCode is { } exitCode)
        {
            details.Add(string.Create(CultureInfo.InvariantCulture, $"exitCode={exitCode}"));
        }

        if (!string.IsNullOrWhiteSpace(state.LogStreamName))
        {
            details.Add($"logStream={state.LogStreamName}");
        }

        return details.Count == 0 ? message : $"{message} [{string.Join(", ", details)}]";
    }

    private static string GetRequiredParameter(IReadOnlyDictionary<string, string> parameters, string key)
    {
        if (!parameters.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"AWS Batch submission requires parameter '{key}'.");
        }

        return value.Trim();
    }

    // Rejected before any client is built: the SDK would otherwise sign requests for an endpoint
    // that is plain HTTP or outside the AWS partitions.
    private static string? GetServiceUrl(IReadOnlyDictionary<string, string> parameters)
        => RefusedServiceUrl(parameters) is { } refusal
            ? throw new InvalidOperationException(refusal)
            : GetOptionalParameter(parameters, AwsBatchParameterKeys.ServiceUrl);

    private static string? RefusedServiceUrl(IReadOnlyDictionary<string, string> parameters)
        => GetOptionalParameter(parameters, AwsBatchParameterKeys.ServiceUrl) is { } serviceUrl
            && AwsSdkBatchJobClient.ValidateServiceUrl(serviceUrl) is { } error
                ? $"AWS Batch parameter '{AwsBatchParameterKeys.ServiceUrl}' {error}"
                : null;

    private static BatchComputeObservation RefusedEndpointObservation(string? providerId, ExecutionJobStatus status, string refusal)
        => new()
        {
            Status = status,
            ProviderOperationId = providerId,
            PercentComplete = 100,
            Message = refusal
        };

    private static string ProviderError(Exception ex) => ProviderErrorBodyRedactor.Redact(ex.Message);

    private static string? GetOptionalParameter(IReadOnlyDictionary<string, string> parameters, string key)
        => parameters.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    private static int? TryParseInt(IReadOnlyDictionary<string, string> parameters, string key)
    {
        if (!parameters.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    internal static partial class Log
    {
        [LoggerMessage(9060, LogLevel.Warning, "AWS Batch job for execution job {OperationId} is submitted without the honua:stack tag: set ControlPlane:AwsBatch:StackName (or Observability:Heartbeat:StackName) so IAM can limit cancel and terminate to this install's jobs")]
        public static partial void BatchJobSubmittedWithoutStackTag(ILogger logger, string operationId);

        [LoggerMessage(9040, LogLevel.Information, "Submitted AWS Batch job {OperationId} ({ProviderJobId}) to queue {JobQueue} using definition {JobDefinition}")]
        public static partial void BatchJobSubmitted(ILogger logger, string operationId, string providerJobId, string jobQueue, string jobDefinition);

        [LoggerMessage(9041, LogLevel.Debug, "Observed AWS Batch job {OperationId} ({ProviderJobId}) at state {AwsStatus} (mapped to {MappedStatus})")]
        public static partial void BatchJobObserved(ILogger logger, string operationId, string providerJobId, string awsStatus, string mappedStatus);

        [LoggerMessage(9042, LogLevel.Warning, "AWS Batch job {OperationId} provider id {ProviderJobId} was not found during observation")]
        public static partial void BatchJobNotFound(ILogger logger, string operationId, string providerJobId);

        [LoggerMessage(9043, LogLevel.Information, "Cancelled AWS Batch job {OperationId} ({ProviderJobId}) from state {AwsStatus}")]
        public static partial void BatchJobCancelled(ILogger logger, string operationId, string providerJobId, string awsStatus);

        [LoggerMessage(9044, LogLevel.Information, "Terminated AWS Batch job {OperationId} ({ProviderJobId}) from state {AwsStatus}")]
        public static partial void BatchJobTerminated(ILogger logger, string operationId, string providerJobId, string awsStatus);

        [LoggerMessage(9045, LogLevel.Warning, "AWS Batch submission outcome is uncertain for execution job {OperationId} (job name {JobName}): {ErrorMessage}")]
        public static partial void BatchJobSubmissionUncertain(ILogger logger, string operationId, string jobName, string errorMessage);

        [LoggerMessage(9046, LogLevel.Warning, "AWS Batch rejected submission for execution job {OperationId} (job name {JobName}): {ErrorMessage}")]
        public static partial void BatchJobSubmissionFailed(ILogger logger, string operationId, string jobName, string errorMessage);

        [LoggerMessage(9047, LogLevel.Debug, "AWS Batch observation failed for execution job {OperationId} ({ProviderJobId}): {ErrorMessage}")]
        public static partial void BatchJobObservationFailed(ILogger logger, string operationId, string providerJobId, string errorMessage);

        [LoggerMessage(9048, LogLevel.Warning, "AWS Batch cancellation failed for execution job {OperationId} ({ProviderJobId}): {ErrorMessage}")]
        public static partial void BatchJobCancellationFailed(ILogger logger, string operationId, string providerJobId, string errorMessage);

        [LoggerMessage(9049, LogLevel.Information, "Discovered AWS Batch job for execution job {OperationId} (pending name {PendingJobName}) as {ProviderJobId} in state {AwsStatus}")]
        public static partial void BatchJobDiscoveryResolved(ILogger logger, string operationId, string pendingJobName, string providerJobId, string awsStatus);
    }
}
