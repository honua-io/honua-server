// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Microsoft.Extensions.Options;

#if !HONUA_EXCLUDE_AZURE
namespace Honua.ControlPlane;

internal sealed partial class AzureBatchComputeBackend(
    IAzureBatchClient batchClient,
    IOptions<ControlPlaneOptions> options,
    ILogger<AzureBatchComputeBackend> logger) : IBatchComputeBackend
{
    internal const string BackendIdentifier = "honua-azure-batch";
    internal static TimeSpan MissingRegistrationGracePeriod => TimeSpan.FromMinutes(2);

    private const string ParamAccountUrl = "azure.batch.account_url";
    private const string ParamPoolId = "azure.batch.pool_id";
    private const string ParamContainerImage = "azure.batch.container_image";
    private const string ParamContainerRunOptions = "azure.batch.container_run_options";
    private const string ParamCommandLine = "azure.batch.command_line";
    private const string ParamMaxTaskRetryCount = "azure.batch.max_task_retry_count";
    private const string ParamTaskTimeoutMinutes = "azure.batch.task_timeout_minutes";
    private const string ParamOutputContainerUrl = "azure.storage.output_container_url";
    private const string EnvPrefix = "azure.batch.env.";
    private const string GenericEnvPrefix = "env.";
    private const int MaxAllowedTaskRetryCount = 10;
    private const int MaxAllowedTaskTimeoutMinutes = 7 * 24 * 60;

    internal AzureBatchComputeBackend(
        IAzureBatchClient batchClient,
        ILogger<AzureBatchComputeBackend> logger)
        : this(batchClient, Options.Create(new ControlPlaneOptions()), logger)
    {
    }

    public string BackendName => BackendIdentifier;

    public BatchComputeTargetKind TargetKind => BatchComputeTargetKind.AzureBatch;

    public Task<BatchComputeBackendCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
    {
        var configuredImageMaximum = options.Value.AzureBatch.ImageContracts
            .Where(contract => !string.IsNullOrWhiteSpace(contract.Image))
            .Select(contract => Math.Max(1, contract.MaxSupportedContractVersion))
            .DefaultIfEmpty(1)
            .Max();
        return Task.FromResult(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true,
            SupportsLogStreaming = false,
            SupportsProgressPolling = true,
            SupportsRetry = true,
            SupportsArtifactStaging = true,
            MaxSupportedContractVersion = Math.Max(1, configuredImageMaximum)
        });
    }

    public async Task<BatchComputeSubmissionResult> StartAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        cancellationToken.ThrowIfCancellationRequested();

        var parameters = job.Spec.Parameters;
        var accountUrl = RequireParameter(parameters, ParamAccountUrl);
        var poolId = RequireParameter(parameters, ParamPoolId);
        var containerImage = GetParameter(parameters, ParamContainerImage) ?? job.Spec.Artifact?.Trim();
        if (RejectSubmission(job, accountUrl, containerImage) is { } rejected)
        {
            return rejected;
        }

        var submission = BuildSubmission(job, (accountUrl, poolId, containerImage));
        if (ValidateSubmissionParameters(submission) is { } paramRejection)
        {
            return new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Failed,
                Message = paramRejection
            };
        }

        // Validate the pool up front: empty/non-resizing pools would otherwise cause the
        // task to queue indefinitely in `preparing` with no operator signal. Design brief
        // calls this out as the StartAsync mitigation for the zero-node pool risk.
        var poolValidation = await ValidatePoolAsync(accountUrl, poolId, submission.JobId, cancellationToken)
            .ConfigureAwait(false);
        if (poolValidation != null)
        {
            return poolValidation;
        }

        try
        {
            var status = await batchClient.CreateJobAsync(submission, cancellationToken).ConfigureAwait(false);
            if (status == HttpStatusCode.Conflict)
            {
                Log.JobAlreadyExists(logger, job.OperationId, submission.JobId, poolId);
            }
            else
            {
                Log.JobSubmitted(logger, job.OperationId, submission.JobId, poolId);
                ControlPlaneTelemetry.RecordExecutionSubmission(job);
            }

            return new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Queued,
                ProviderOperationId = submission.JobId,
                Message = status == HttpStatusCode.Conflict
                    ? $"Azure Batch job '{submission.JobId}' already exists in pool '{poolId}'; resuming observation."
                    : $"Azure Batch job '{submission.JobId}' queued in pool '{poolId}'."
            };
        }
        catch (HttpRequestException ex)
        {
            Log.JobSubmissionFailed(logger, job.OperationId, submission.JobId, ex.Message);
            // Preserve the deterministic JobId even on failure: a timeout or late error may
            // still leave the job accepted at Azure Batch, and we need the id to observe or
            // cancel it during reconciliation rather than orphaning the provider resource.
            if (IsSubmissionOutcomeUncertain(ex))
            {
                return new BatchComputeSubmissionResult
                {
                    Status = ExecutionJobStatus.Queued,
                    ProviderOperationId = submission.JobId,
                    Message = "Azure Batch submission outcome is uncertain. Reconciliation will verify whether the provider accepted the job."
                };
            }

            return new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Failed,
                ProviderOperationId = submission.JobId,
                Message = "Azure Batch rejected job submission."
            };
        }
    }

    public async Task<BatchComputeObservation> ObserveAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        cancellationToken.ThrowIfCancellationRequested();

        var parameters = job.Spec.Parameters;
        var providerJobId = job.ProviderOperationId ?? BuildJobId(job.OperationId);

        // A missing account URL is adapter-surface misconfiguration, not a transient fault: return
        // a terminal Failed observation (mirroring the Kubernetes backend's classification) so the
        // reconciler can finalize the job instead of an InvalidOperationException faulting every
        // reconcile poll and leaving the record non-terminal forever.
        if (AccountUrlRefusal(parameters) is { } accountUrlError)
        {
            Log.JobObservationFailed(logger, job.OperationId, providerJobId, accountUrlError);
            return new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Failed,
                ProviderOperationId = providerJobId,
                PercentComplete = 100,
                Message = accountUrlError
            };
        }

        var accountUrl = GetParameter(parameters, ParamAccountUrl)!;

        try
        {
            var state = await batchClient.GetJobStateAsync(accountUrl, providerJobId, cancellationToken).ConfigureAwait(false);
            return MapObservation(job, providerJobId, state);
        }
        catch (HttpRequestException ex)
        {
            Log.JobObservationFailed(logger, job.OperationId, providerJobId, ex.Message);
            return new BatchComputeObservation
            {
                Status = job.Status,
                ProviderOperationId = providerJobId,
                PercentComplete = job.PercentComplete,
                Message = "Azure Batch observation failed."
            };
        }
    }

    public async Task<BatchComputeObservation> CancelAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        cancellationToken.ThrowIfCancellationRequested();

        var parameters = job.Spec.Parameters;
        var providerJobId = job.ProviderOperationId ?? BuildJobId(job.OperationId);

        // Terminal misconfiguration: there is no reachable provider job to terminate or drain, so
        // finalize the cancellation instead of throwing out of the cancellation path.
        if (AccountUrlRefusal(parameters) is { } accountUrlError)
        {
            Log.JobCancellationFailed(logger, job.OperationId, providerJobId, accountUrlError);
            return new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Cancelled,
                ProviderOperationId = providerJobId,
                PercentComplete = 100,
                Message = accountUrlError
            };
        }

        var accountUrl = GetParameter(parameters, ParamAccountUrl)!;

        try
        {
            // Azure Batch `Job - Terminate` returns 202 Accepted and the job enters a
            // `terminating` phase before `completed`. Issue the (idempotent) terminate
            // request, then observe the current task state so the reconciler does not
            // stamp the record terminal while Batch is still draining the task.
            // MapObservation routes CompletedFailure back to Cancelled once the task
            // finishes, because the cancellation intent is carried on the record.
            await batchClient.TerminateJobAsync(accountUrl, providerJobId, cancellationToken).ConfigureAwait(false);
            Log.JobCancelled(logger, job.OperationId, providerJobId);

            var state = await batchClient.GetJobStateAsync(accountUrl, providerJobId, cancellationToken).ConfigureAwait(false);
            var observed = MapObservation(job, providerJobId, state);
            return observed with
            {
                Message = observed.Status.IsTerminal()
                    ? observed.Message
                    : $"Azure Batch termination requested for job '{providerJobId}'; {observed.Message}"
            };
        }
        catch (HttpRequestException ex)
        {
            Log.JobCancellationFailed(logger, job.OperationId, providerJobId, ex.Message);
            return new BatchComputeObservation
            {
                Status = job.Status,
                ProviderOperationId = providerJobId,
                PercentComplete = job.PercentComplete,
                Message = "Azure Batch cancellation failed."
            };
        }
    }

    internal static BatchComputeObservation MapObservation(
        ExecutionJobRecord job,
        string providerJobId,
        AzureBatchJobState state)
    {
        return state.ExecutionState switch
        {
            AzureBatchTaskExecutionState.NotFound => MapMissingObservation(job, providerJobId),
            AzureBatchTaskExecutionState.Active => new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Queued,
                ProviderOperationId = providerJobId,
                PercentComplete = 0,
                Message = BuildStatusMessage("queued", state)
            },
            AzureBatchTaskExecutionState.Preparing => new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Provisioning,
                ProviderOperationId = providerJobId,
                PercentComplete = 0,
                Message = BuildStatusMessage("preparing", state)
            },
            AzureBatchTaskExecutionState.Running => new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Running,
                ProviderOperationId = providerJobId,
                PercentComplete = null,
                Message = BuildStatusMessage("running", state)
            },
            AzureBatchTaskExecutionState.CompletedSuccess => new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Succeeded,
                ProviderOperationId = providerJobId,
                PercentComplete = 100,
                Message = BuildStatusMessage("succeeded", state)
            },
            AzureBatchTaskExecutionState.Cancelled => new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Cancelled,
                ProviderOperationId = providerJobId,
                PercentComplete = 100,
                Message = BuildStatusMessage("cancelled", state)
            },
            // CompletedFailure. If the canonical record already knows it was cancelled
            // (or has an outstanding cancellation request), keep that intent: Azure Batch
            // represents user termination as a completed failure, so the cancelled signal
            // on the durable record is what distinguishes real failures from cancellations.
            _ when job.Status == ExecutionJobStatus.Cancelled || job.CancellationRequestedAt.HasValue => new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Cancelled,
                ProviderOperationId = providerJobId,
                PercentComplete = 100,
                Message = state.FailureMessage ?? BuildStatusMessage("cancelled", state)
            },
            _ => new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Failed,
                ProviderOperationId = providerJobId,
                PercentComplete = 100,
                Message = state.FailureMessage ?? BuildStatusMessage("failed", state)
            }
        };
    }

    private static BatchComputeObservation MapMissingObservation(ExecutionJobRecord job, string providerJobId)
    {
        if (job.Status.IsTerminal())
        {
            return new BatchComputeObservation
            {
                Status = job.Status,
                ProviderOperationId = providerJobId,
                PercentComplete = job.PercentComplete,
                Message = job.CurrentPhase ?? $"Azure Batch job '{providerJobId}' is no longer visible after reaching terminal state."
            };
        }

        if (HasMissingRegistrationExpired(job))
        {
            return job.CancellationRequestedAt.HasValue
                ? new BatchComputeObservation
                {
                    Status = ExecutionJobStatus.Cancelled,
                    ProviderOperationId = providerJobId,
                    PercentComplete = 100,
                    Message = $"Azure Batch job '{providerJobId}' never registered before cancellation completed."
                }
                : new BatchComputeObservation
                {
                    Status = ExecutionJobStatus.Failed,
                    ProviderOperationId = providerJobId,
                    PercentComplete = 100,
                    Message = $"Azure Batch job '{providerJobId}' did not register with the scheduler after submission."
                };
        }

        return new BatchComputeObservation
        {
            Status = job.Status switch
            {
                ExecutionJobStatus.Provisioning => ExecutionJobStatus.Provisioning,
                ExecutionJobStatus.Running => ExecutionJobStatus.Running,
                _ => ExecutionJobStatus.Queued
            },
            ProviderOperationId = providerJobId,
            PercentComplete = job.PercentComplete,
            Message = $"Azure Batch job '{providerJobId}' has not yet registered with the scheduler."
        };
    }

    private static bool HasMissingRegistrationExpired(ExecutionJobRecord job)
    {
        if (string.IsNullOrWhiteSpace(job.ProviderOperationId) && job.AttemptCount == 0)
        {
            return false;
        }

        return DateTimeOffset.UtcNow - job.UpdatedAt >= MissingRegistrationGracePeriod;
    }

    private static bool IsSubmissionOutcomeUncertain(HttpRequestException ex)
    {
        if (ex.StatusCode is null)
        {
            return true;
        }

        return ex.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            || (int)ex.StatusCode >= 500;
    }

    private static string BuildStatusMessage(string canonicalStatus, AzureBatchJobState state)
    {
        var rawState = string.IsNullOrWhiteSpace(state.RawTaskState) ? "unknown" : state.RawTaskState;
        var retry = state.RetryCount is > 0 ? $" (retries consumed: {state.RetryCount})" : string.Empty;
        var exitCode = state.ExitCode is not null ? $" (exit code: {state.ExitCode})" : string.Empty;
        return $"Azure Batch task is {canonicalStatus}; raw state '{rawState}'{retry}{exitCode}.";
    }

    private async Task<BatchComputeSubmissionResult?> ValidatePoolAsync(
        string accountUrl,
        string poolId,
        string submissionJobId,
        CancellationToken cancellationToken)
    {
        AzureBatchPoolState poolState;
        try
        {
            poolState = await batchClient.GetPoolStateAsync(accountUrl, poolId, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            // A null/5xx/timeout/throttle status signals an ambiguous transport or credential
            // problem rather than a definite "pool is bad" answer. Skipping validation lets
            // the submission attempt itself run through StartAsync's uncertain-outcome path
            // (which keeps the record Queued for reconciliation) instead of prematurely
            // stamping the durable record terminal Failed on a transient auth/network blip.
            if (IsSubmissionOutcomeUncertain(ex))
            {
                Log.PoolValidationTransient(logger, poolId, ex.Message);
                return null;
            }

            // Definite pool lookup failures (404 not found, 403 authorization) are
            // misconfiguration: fail fast with an actionable message instead of silently
            // queuing a task that will never execute.
            Log.PoolValidationFailed(logger, poolId, ex.Message);
            return new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Failed,
                ProviderOperationId = submissionJobId,
                Message = $"Azure Batch pool '{poolId}' is not reachable."
            };
        }

        // `deleting`/`upgrading` pools cannot accept new task assignments, and a pool with
        // no current or target nodes will never schedule work. Fail fast with a descriptive
        // message instead of letting the task sit in `preparing` until the operator notices.
        if (!string.IsNullOrWhiteSpace(poolState.State)
            && !string.Equals(poolState.State, "active", StringComparison.OrdinalIgnoreCase))
        {
            Log.PoolValidationRejected(logger, poolId, poolState.State, poolState.AllocationState);
            return new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Failed,
                ProviderOperationId = submissionJobId,
                Message = $"Azure Batch pool '{poolId}' is in state '{poolState.State}' and cannot accept new tasks."
            };
        }

        var currentNodes = poolState.DedicatedNodes + poolState.LowPriorityNodes;
        var targetNodes = poolState.TargetDedicatedNodes + poolState.TargetLowPriorityNodes;
        if (currentNodes == 0 && targetNodes == 0)
        {
            Log.PoolValidationRejected(logger, poolId, poolState.State ?? "unknown", poolState.AllocationState);
            return new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Failed,
                ProviderOperationId = submissionJobId,
                Message = $"Azure Batch pool '{poolId}' has no current or target nodes; submission would queue indefinitely."
            };
        }

        return null;
    }

    internal static string BuildJobId(string operationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);

        // Azure Batch job ids are limited to 64 chars of [A-Za-z0-9_-]. Sanitize and
        // preserve a deterministic SHA-256 suffix when truncating so distinct long ids
        // sharing a prefix never collide on HTTP 409.
        var sanitized = new char[operationId.Length];
        for (var i = 0; i < operationId.Length; i++)
        {
            var ch = operationId[i];
            sanitized[i] = char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-';
        }

        var candidate = $"honua-{new string(sanitized)}";
        if (candidate.Length <= 64)
        {
            return candidate;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operationId)))[..12];
        var headLength = 64 - 1 - hash.Length;
        var head = candidate[..headLength].TrimEnd('-');
        return $"{(head.Length == 0 ? "honua" : head)}-{hash}";
    }

    // The default command line resolves workload/job identity from the task environment
    // rather than string-interpolating them, so human-readable workload names (e.g.,
    // "Python GP") do not split into multiple arguments via shell word-splitting.
    // HONUA_WORKLOAD_NAME and HONUA_JOB_ID are always populated in CollectEnvironmentSettings.
    private const string DefaultCommandLine =
        "/bin/bash -c 'exec /app/run-workload --workload \"$HONUA_WORKLOAD_NAME\" --job \"$HONUA_JOB_ID\"'";

    private static AzureBatchJobSubmission BuildSubmission(
        ExecutionJobRecord job,
        (string AccountUrl, string PoolId, string? ContainerImage) target)
    {
        var parameters = job.Spec.Parameters;
        return new AzureBatchJobSubmission
        {
            AccountUrl = target.AccountUrl,
            JobId = BuildJobId(job.OperationId),
            PoolId = target.PoolId,
            CommandLine = GetParameter(parameters, ParamCommandLine) ?? DefaultCommandLine,
            ContainerImage = target.ContainerImage,
            ContainerRunOptions = GetParameter(parameters, ParamContainerRunOptions),
            MaxTaskRetryCount = Math.Clamp(ParseIntOrDefault(parameters, ParamMaxTaskRetryCount, 2), 0, MaxAllowedTaskRetryCount),
            TaskTimeout = ParseTimeoutMinutes(parameters, ParamTaskTimeoutMinutes, defaultMinutes: 120),
            OutputContainerUrl = GetParameter(parameters, ParamOutputContainerUrl),
            EnvironmentSettings = CollectEnvironmentSettings(job, parameters)
        };
    }

    private static Dictionary<string, string> CollectEnvironmentSettings(
        ExecutionJobRecord job,
        IReadOnlyDictionary<string, string> parameters)
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        ApplyEnvironmentSettings(settings, parameters, GenericEnvPrefix);
        ApplyEnvironmentSettings(settings, parameters, EnvPrefix);

        // Stamp after pass-through settings so a workload cannot override identity or launch vars.
        StampWorkloadIdentity(settings, job);
        foreach (var variable in ExecutionWorkerLaunchEnvironment.Build(job, job.AttemptCount + 1))
        {
            settings[variable.Key] = variable.Value;
        }

        return settings;
    }

    private static void StampWorkloadIdentity(Dictionary<string, string> settings, ExecutionJobRecord job)
    {
        settings["HONUA_JOB_ID"] = job.OperationId;
        settings["HONUA_WORKLOAD_ID"] = job.Spec.WorkloadId ?? string.Empty;
        settings["HONUA_WORKLOAD_NAME"] = job.Spec.WorkloadName;
        settings["HONUA_WORKLOAD_KIND"] = job.Spec.Kind.ToString();
        if (!string.IsNullOrWhiteSpace(job.Spec.RuntimeProfile))
        {
            settings["HONUA_RUNTIME_PROFILE"] = job.Spec.RuntimeProfile;
        }
        else
        {
            settings.Remove("HONUA_RUNTIME_PROFILE");
        }
    }

    private BatchComputeSubmissionResult? RejectSubmission(ExecutionJobRecord job, string accountUrl, string? containerImage)
    {
        var imageContractVersion = ResolveImageMaxSupportedContractVersion(containerImage);
        var message = AzureBatchDataPlaneClient.ValidateAccountUrl(accountUrl)
            ?? (job.Spec.ContractVersion > imageContractVersion
                ? $"Azure Batch worker image '{containerImage ?? "<none>"}' supports execution contract "
                    + $"version {imageContractVersion}, but the job requires version {job.Spec.ContractVersion}."
                : null);

        return message is null
            ? null
            : new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Failed,
                Message = message
            };
    }

    // A missing or policy-violating account URL is terminal misconfiguration: the data-plane client
    // refuses to send a token to it, so retrying every reconcile poll could never succeed.
    private static string? AccountUrlRefusal(IReadOnlyDictionary<string, string> parameters)
        => GetParameter(parameters, ParamAccountUrl) is { } accountUrl
            ? AzureBatchDataPlaneClient.ValidateAccountUrl(accountUrl)
            : MissingParameterMessage(ParamAccountUrl);

    private int ResolveImageMaxSupportedContractVersion(string? image)
    {
        return image is null
            ? 1
            : options.Value.AzureBatch.ImageContracts
                .Where(contract => string.Equals(contract.Image, image, StringComparison.Ordinal))
                .Select(contract => Math.Max(1, contract.MaxSupportedContractVersion))
                .DefaultIfEmpty(1)
                .Max();
    }

    private static void ApplyEnvironmentSettings(
        Dictionary<string, string> settings,
        IReadOnlyDictionary<string, string> parameters,
        string prefix)
    {
        foreach (var (key, value) in parameters)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var name = key[prefix.Length..];
            if (!string.IsNullOrWhiteSpace(name) && !ExecutionWorkerLaunchEnvironment.IsReserved(name))
            {
                settings[name] = value;
            }
        }
    }

    private static string? GetParameter(IReadOnlyDictionary<string, string> parameters, string key)
        => parameters.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    private static string RequireParameter(IReadOnlyDictionary<string, string> parameters, string key)
    {
        var value = GetParameter(parameters, key);
        if (string.IsNullOrEmpty(value))
        {
            throw new InvalidOperationException(MissingParameterMessage(key));
        }

        return value;
    }

    private static string MissingParameterMessage(string key)
        => $"Azure Batch execution workload is missing required parameter '{key}'.";

    private static int ParseIntOrDefault(IReadOnlyDictionary<string, string> parameters, string key, int defaultValue)
    {
        var raw = GetParameter(parameters, key);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
            ? parsed
            : defaultValue;
    }

    private static string? ValidateSubmissionParameters(AzureBatchJobSubmission submission)
    {
        if (!string.Equals(submission.CommandLine, DefaultCommandLine, StringComparison.Ordinal))
        {
            return $"Azure Batch parameter '{ParamCommandLine}' is not permitted.";
        }

        if (!string.IsNullOrWhiteSpace(submission.ContainerRunOptions))
        {
            return $"Azure Batch parameter '{ParamContainerRunOptions}' is not permitted.";
        }

        if (!string.IsNullOrWhiteSpace(submission.ContainerImage)
            && submission.ContainerImage.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)))
        {
            return $"Azure Batch parameter '{ParamContainerImage}' contains invalid characters.";
        }

        return ValidateOutputContainerUrl(submission.OutputContainerUrl);
    }

    private static string? ValidateOutputContainerUrl(string? outputContainerUrl)
    {
        if (string.IsNullOrWhiteSpace(outputContainerUrl))
        {
            return null;
        }

        if (!Uri.TryCreate(outputContainerUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            return $"Azure Batch parameter '{ParamOutputContainerUrl}' must be an absolute HTTPS URL without userinfo.";
        }

        var host = uri.DnsSafeHost;
        if (OutboundHttpUrlValidator.IsLocalhostHostName(host)
            || string.Equals(host.TrimEnd('.'), "metadata.google.internal", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host, out var ip) && OutboundHttpUrlValidator.IsPrivateOrReservedAddress(ip)))
        {
            return $"Azure Batch parameter '{ParamOutputContainerUrl}' must not target a private, loopback, or link-local address.";
        }

        return null;
    }

    private static TimeSpan? ParseTimeoutMinutes(
        IReadOnlyDictionary<string, string> parameters,
        string key,
        int defaultMinutes)
    {
        var raw = GetParameter(parameters, key);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultMinutes > 0 ? TimeSpan.FromMinutes(Math.Min(defaultMinutes, MaxAllowedTaskTimeoutMinutes)) : null;
        }

        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) && minutes > 0)
        {
            return TimeSpan.FromMinutes(Math.Min(minutes, MaxAllowedTaskTimeoutMinutes));
        }

        return defaultMinutes > 0 ? TimeSpan.FromMinutes(Math.Min(defaultMinutes, MaxAllowedTaskTimeoutMinutes)) : null;
    }

    private static partial class Log
    {
        [LoggerMessage(9080, LogLevel.Information, "Submitted execution job {OperationId} as Azure Batch job {JobId} in pool {PoolId}")]
        public static partial void JobSubmitted(ILogger logger, string operationId, string jobId, string poolId);

        [LoggerMessage(9081, LogLevel.Warning, "Azure Batch submission failed for execution job {OperationId} (batch job {JobId}): {ErrorMessage}")]
        public static partial void JobSubmissionFailed(ILogger logger, string operationId, string jobId, string errorMessage);

        [LoggerMessage(9082, LogLevel.Debug, "Azure Batch observation failed for execution job {OperationId} (batch job {JobId}): {ErrorMessage}")]
        public static partial void JobObservationFailed(ILogger logger, string operationId, string jobId, string errorMessage);

        [LoggerMessage(9083, LogLevel.Warning, "Azure Batch cancellation failed for execution job {OperationId} (batch job {JobId}): {ErrorMessage}")]
        public static partial void JobCancellationFailed(ILogger logger, string operationId, string jobId, string errorMessage);

        [LoggerMessage(9084, LogLevel.Information, "Cancelled execution job {OperationId} via Azure Batch job {JobId}")]
        public static partial void JobCancelled(ILogger logger, string operationId, string jobId);

        [LoggerMessage(9085, LogLevel.Warning, "Azure Batch pool {PoolId} validation failed: {ErrorMessage}")]
        public static partial void PoolValidationFailed(ILogger logger, string poolId, string errorMessage);

        [LoggerMessage(9088, LogLevel.Debug, "Azure Batch pool {PoolId} validation deferred due to transient lookup error: {ErrorMessage}")]
        public static partial void PoolValidationTransient(ILogger logger, string poolId, string errorMessage);

        [LoggerMessage(9086, LogLevel.Warning, "Azure Batch pool {PoolId} rejected submission (state: {State}, allocationState: {AllocationState})")]
        public static partial void PoolValidationRejected(ILogger logger, string poolId, string state, string? allocationState);

        [LoggerMessage(9087, LogLevel.Information, "Execution job {OperationId} already exists as Azure Batch job {JobId} in pool {PoolId}; resuming observation")]
        public static partial void JobAlreadyExists(ILogger logger, string operationId, string jobId, string poolId);
    }
}
#endif
