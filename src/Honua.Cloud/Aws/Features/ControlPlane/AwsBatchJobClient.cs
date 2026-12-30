// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using Amazon.Batch;
using Amazon.Batch.Model;
using Honua.Cloud.Aws.Features;
using Honua.Core.Features.Infrastructure.Validation;

namespace Honua.ControlPlane;

internal sealed record AwsBatchEnvironmentOverride(string Name, string Value);

internal enum BatchIsolationMode
{
    None = 0,
    CredentialFreeFargate = 1,
    CredentialFreeManagedGpu = 2,
}

internal sealed record AwsBatchJobSubmission
{
    public bool RequireCredentialFreeCustomCode { get; init; }

    public BatchIsolationMode IsolationMode { get; init; }

    public string? ExpectedCustomCodeImage { get; init; }

    public int? ExpectedGpuCount { get; init; }

    public required string JobName { get; init; }

    public required string JobDefinition { get; init; }

    public required string JobQueue { get; init; }

    public IReadOnlyList<AwsBatchEnvironmentOverride> EnvironmentOverrides { get; init; } = [];

    public int? Vcpus { get; init; }

    public int? MemoryMib { get; init; }

    public int? GpuCount { get; init; }

    public int? AttemptDurationSeconds { get; init; }

    public int? RetryAttempts { get; init; }

    public string? ShareIdentifier { get; init; }

    // Tags let the install's IAM policy limit cancel and terminate to the jobs this stack submitted.
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

internal sealed record AwsBatchSubmitResult
{
    public required string JobId { get; init; }

    public string? JobArn { get; init; }

    public required string JobName { get; init; }
}

internal sealed record AwsBatchJobState
{
    public required string JobId { get; init; }

    public string? JobArn { get; init; }

    public string? Status { get; init; }

    public string? StatusReason { get; init; }

    public string? ContainerReason { get; init; }

    public int? ExitCode { get; init; }

    public string? LogStreamName { get; init; }

    public int? AttemptCount { get; init; }

    public double? ObservedRunSeconds { get; init; }
}

internal interface IAwsBatchJobClient
{
    Task<AwsBatchSubmitResult> SubmitJobAsync(
        AwsBatchJobSubmission submission,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default);

    Task<AwsBatchJobState?> DescribeJobAsync(
        string jobId,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AwsBatchJobState>> ListJobsByNameAsync(
        string jobQueue,
        string jobName,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default);

    Task CancelJobAsync(
        string jobId,
        string reason,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default);

    Task TerminateJobAsync(
        string jobId,
        string reason,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default);
}

internal sealed partial class AwsSdkBatchJobClient : IAwsBatchJobClient
{
    // Commercial and China partition endpoints; GovCloud and FIPS hosts also end in amazonaws.com.
    private static readonly string[] ServiceHostSuffixes = [".amazonaws.com", ".amazonaws.com.cn"];

    public async Task<AwsBatchSubmitResult> SubmitJobAsync(
        AwsBatchJobSubmission submission,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(submission);

        // SubmitJob has no idempotency token. Retrying an ambiguous response inside the
        // SDK can start two containers before our durable discovery path gets control.
        using var client = CreateClient(region, serviceUrl, submitting: true);
        var effectiveIsolation = submission.IsolationMode != BatchIsolationMode.None
            ? submission.IsolationMode
            : (submission.RequireCredentialFreeCustomCode ? BatchIsolationMode.CredentialFreeFargate : BatchIsolationMode.None);

        if (effectiveIsolation != BatchIsolationMode.None)
        {
            var definitions = await client.DescribeJobDefinitionsAsync(new DescribeJobDefinitionsRequest
            {
                JobDefinitions = [submission.JobDefinition]
            }, cancellationToken).ConfigureAwait(false);
            var definition = definitions.JobDefinitions?.SingleOrDefault();
            if (definition is null || !string.Equals(definition.JobDefinitionArn, submission.JobDefinition, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Credential-free execution requires an exact verified AWS Batch job-definition revision.");
            }

            if (effectiveIsolation == BatchIsolationMode.CredentialFreeManagedGpu)
            {
                ValidateCredentialFreeGpuDefinition(
                    definition,
                    submission.EnvironmentOverrides,
                    submission.ExpectedGpuCount ?? submission.GpuCount ?? 1);
            }
            else
            {
                ValidateCredentialFreeCustomCodeDefinition(definition, submission.EnvironmentOverrides);
            }

            if (string.IsNullOrWhiteSpace(submission.ExpectedCustomCodeImage) ||
                !submission.ExpectedCustomCodeImage.Contains("@sha256:", StringComparison.Ordinal) ||
                !string.Equals(definition.ContainerProperties.Image, submission.ExpectedCustomCodeImage, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Worker provider image must match the admitted immutable @sha256 digest.");
            }
        }
        var request = BuildSubmitJobRequest(submission);
        var response = await client.SubmitJobAsync(request, cancellationToken).ConfigureAwait(false);
        return new AwsBatchSubmitResult
        {
            JobId = response.JobId,
            JobArn = response.JobArn,
            JobName = response.JobName
        };
    }

    internal static SubmitJobRequest BuildSubmitJobRequest(AwsBatchJobSubmission submission)
    {
        var request = new SubmitJobRequest
        {
            JobName = submission.JobName,
            JobDefinition = submission.JobDefinition,
            JobQueue = submission.JobQueue,
            ContainerOverrides = BuildContainerOverrides(submission)
        };

        if (submission.Tags.Count > 0)
        {
            request.Tags = new Dictionary<string, string>(submission.Tags, StringComparer.Ordinal);
        }

        if (submission.AttemptDurationSeconds.HasValue)
        {
            request.Timeout = new JobTimeout
            {
                AttemptDurationSeconds = submission.AttemptDurationSeconds.Value
            };
        }

        if (submission.RetryAttempts.HasValue && submission.RetryAttempts.Value > 0)
        {
            request.RetryStrategy = new RetryStrategy
            {
                Attempts = submission.RetryAttempts.Value
            };
        }

        if (!string.IsNullOrWhiteSpace(submission.ShareIdentifier))
        {
            request.ShareIdentifier = submission.ShareIdentifier;
        }

        return request;
    }

    internal static void ValidateCredentialFreeCustomCodeDefinition(
        JobDefinition definition, IReadOnlyList<AwsBatchEnvironmentOverride> overrides)
    {
        var container = definition.ContainerProperties;
        var hasInvalidTmpfs = container?.LinuxParameters?.Tmpfs is { Count: > 0 } tmpfsEntries
            && !AreTmpfsEntriesValid(tmpfsEntries, new HashSet<string>(StringComparer.Ordinal));
        if (definition.PlatformCapabilities is not { Count: 1 } ||
            !string.Equals(definition.PlatformCapabilities[0].ToString(), "FARGATE", StringComparison.Ordinal) ||
            definition.EcsProperties is not null || definition.EksProperties is not null || definition.NodeProperties is not null ||
            container is null || !string.IsNullOrWhiteSpace(container.JobRoleArn) ||
            container.Privileged == true || container.ReadonlyRootFilesystem == false ||
            container.User is not "1001" and not "1001:1001" ||
            container.Command is { Count: > 0 } ||
            container.Secrets is { Count: > 0 } || container.Volumes is { Count: > 0 } ||
            container.MountPoints is { Count: > 0 } ||
            container.LinuxParameters?.Devices is { Count: > 0 } || hasInvalidTmpfs ||
            HasForbiddenCustomCodeEnvironment(container.Environment, overrides))
        {
            throw new InvalidOperationException(
                "Custom-code execution requires Fargate, the sanctioned non-root user, no task role, "
                + "no command overrides, no host devices, no mounted volumes or injected secrets, "
                + "hardened tmpfs mount options, and no cloud credential, token, proxy, or loader environment.");
        }
    }

    private static bool HasForbiddenCustomCodeEnvironment(
        List<Amazon.Batch.Model.KeyValuePair>? definitionEnv,
        IReadOnlyList<AwsBatchEnvironmentOverride> overrides)
        => definitionEnv?.Any(entry =>
                IsCredentialEnvironmentName(entry.Name, entry.Value)
                || IsDangerousGpuEnvironmentName(entry.Name)
                || string.Equals(entry.Name, "HONUA_JOB_TOKEN", StringComparison.OrdinalIgnoreCase)) == true
           || overrides.Any(entry =>
                IsCredentialEnvironmentName(entry.Name, entry.Value)
                || IsDangerousGpuEnvironmentName(entry.Name)
                || string.Equals(entry.Name, "HONUA_JOB_TOKEN", StringComparison.OrdinalIgnoreCase));

    internal static void ValidateCredentialFreeGpuDefinition(
        JobDefinition definition,
        IReadOnlyList<AwsBatchEnvironmentOverride> overrides,
        int expectedGpuCount)
    {
        if (expectedGpuCount < 1)
        {
            throw new InvalidOperationException("Managed GPU pack execution requires a positive release-pinned GPU count.");
        }

        var container = definition.ContainerProperties;
        var hasExpectedGpu = container?.ResourceRequirements?.Any(req =>
            string.Equals(req.Type?.Value, "GPU", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(req.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            && parsed == expectedGpuCount) == true;
        var hasImdsDisabled = container?.Environment?.Any(entry =>
            string.Equals(entry.Name, "AWS_EC2_METADATA_DISABLED", StringComparison.Ordinal)
            && string.Equals(entry.Value, "true", StringComparison.OrdinalIgnoreCase)) == true;
        var hasHostDevices = container?.LinuxParameters?.Devices is { Count: > 0 };
        var shmExceedsCap = container?.LinuxParameters?.SharedMemorySize is > 16384;
        var hasCommandOverride = container?.Command is { Count: > 0 };
        var hasExecutionRole = !string.IsNullOrWhiteSpace(container?.ExecutionRoleArn);
        var hasReadonlyRootFs = container?.ReadonlyRootFilesystem == true;
        var hasValidScratch = HasValidEphemeralScratch(container);
        var hasForbiddenDefinitionEnv = container?.Environment?.Any(entry =>
            IsCredentialEnvironmentName(entry.Name, entry.Value)
            || IsDangerousGpuEnvironmentName(entry.Name)
            || string.Equals(entry.Name, "HONUA_JOB_TOKEN", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Name, "HONUA_MODEL_WEIGHTS_URL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Name, "HONUA_ALLOWED_STAC_HOSTS", StringComparison.OrdinalIgnoreCase)) == true;
        var hasForbiddenOverride = overrides.Any(entry =>
            IsCredentialEnvironmentName(entry.Name, entry.Value)
            || IsDangerousGpuEnvironmentName(entry.Name)
            || string.Equals(entry.Name, "HONUA_JOB_TOKEN", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.Name, "HONUA_MODEL_WEIGHTS_URL", StringComparison.OrdinalIgnoreCase));

        // Note: AWSSDK.Batch's single-container ContainerProperties.LinuxParameters model does not
        // expose a Capabilities property; capability dropping (ALL) and ulimits are enforced in
        // infrastructure/terraform/modules/aws-serverless/gpu-batch.tf alongside the checks below.
        if (definition.PlatformCapabilities is not { Count: 1 } ||
            !string.Equals(definition.PlatformCapabilities[0].ToString(), "EC2", StringComparison.Ordinal) ||
            definition.EcsProperties is not null || definition.EksProperties is not null || definition.NodeProperties is not null ||
            container is null || !string.IsNullOrWhiteSpace(container.JobRoleArn) || !hasExecutionRole ||
            container.Privileged == true || !hasReadonlyRootFs || !hasValidScratch || hasCommandOverride ||
            container.User is not "1001" and not "1001:1001" ||
            container.Secrets is { Count: > 0 } || hasHostDevices || shmExceedsCap ||
            !hasExpectedGpu || !hasImdsDisabled ||
            hasForbiddenDefinitionEnv ||
            hasForbiddenOverride)
        {
            throw new InvalidOperationException(
                "Managed GPU pack execution requires EC2 (no ecsProperties/eksProperties/nodeProperties), "
                + "exact release-pinned GPU resource requirement, uid 1001:1001, non-privileged, readonlyRootFilesystem "
                + "with bounded ephemeral scratch for /work (no host/EFS/FSx volumes), "
                + "scoped executionRoleArn, no task jobRoleArn, no command overrides, no secrets or host devices, "
                + "AWS_EC2_METADATA_DISABLED=true, and zero secret, proxy, loader, or cloud credential variables.");
        }
    }

    private static bool HasValidEphemeralScratch(ContainerProperties? container)
    {
        if (container is null
            || container.Volumes is { Count: > 0 }
            || container.MountPoints is { Count: > 0 }
            || container.LinuxParameters?.Tmpfs is not { Count: > 0 } tmpfsEntries)
        {
            return false;
        }

        var writablePaths = new HashSet<string>(StringComparer.Ordinal);
        if (!AreTmpfsEntriesValid(tmpfsEntries, writablePaths))
        {
            return false;
        }

        return writablePaths.Contains("/work")
            || (writablePaths.Contains("/work/out") && writablePaths.Contains("/work/models"));
    }

    private static bool AreTmpfsEntriesValid(List<Tmpfs> tmpfsEntries, HashSet<string> writablePaths)
    {
        foreach (var entry in tmpfsEntries)
        {
            if (entry is null || entry.Size is not (> 0 and <= 65_536))
            {
                return false;
            }

            var path = NormalizeContainerPath(entry.ContainerPath);
            if (!IsAllowedScratchMountPath(path) || !HasRequiredTmpfsMountOptions(entry.MountOptions))
            {
                return false;
            }

            writablePaths.Add(path);
        }

        return true;
    }

    private static bool HasRequiredTmpfsMountOptions(List<string>? mountOptions)
    {
        if (mountOptions is null || mountOptions.Count == 0)
        {
            return false;
        }

        var hasNoExec = false;
        var hasNoSuid = false;
        var hasNoDev = false;
        foreach (var opt in mountOptions)
        {
            if (string.Equals(opt, "exec", StringComparison.OrdinalIgnoreCase)
                || string.Equals(opt, "suid", StringComparison.OrdinalIgnoreCase)
                || string.Equals(opt, "dev", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            hasNoExec |= string.Equals(opt, "noexec", StringComparison.OrdinalIgnoreCase);
            hasNoSuid |= string.Equals(opt, "nosuid", StringComparison.OrdinalIgnoreCase);
            hasNoDev |= string.Equals(opt, "nodev", StringComparison.OrdinalIgnoreCase);
        }

        return hasNoExec && hasNoSuid && hasNoDev;
    }

    private static string NormalizeContainerPath(string? path)
        => string.IsNullOrWhiteSpace(path) ? string.Empty : path.Trim().TrimEnd('/');

    private static bool IsAllowedScratchMountPath(string normalizedPath)
        => normalizedPath is "/work" or "/work/out" or "/work/models" or "/work/src" or "/tmp";

    private static readonly HashSet<string> DangerousBatchEnvironmentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "LD_PRELOAD",
        "LD_LIBRARY_PATH",
        "LD_AUDIT",
        "PYTHONPATH",
        "PYTHONSTARTUP",
        "PYTHONHOME",
        "PYTHONUSERBASE",
        "HTTPS_PROXY",
        "HTTP_PROXY",
        "ALL_PROXY",
        "NO_PROXY",
        "GDAL_HTTP_PROXY",
        "GDAL_DRIVER_PATH",
        "GDAL_CONFIG_FILE",
        "CURL_CA_BUNDLE",
        "SSL_CERT_FILE",
        "SSL_CERT_DIR",
        "REQUESTS_CA_BUNDLE",
        "NODE_OPTIONS",
        "NODE_EXTRA_CA_CERTS",
        "DOTNET_STARTUP_HOOKS",
        "DOTNET_ADDITIONAL_DEPS",
        "DOTNET_SHARED_STORE",
        "BASH_ENV",
        "ENV",
        "JAVA_TOOL_OPTIONS",
        "_JAVA_OPTIONS",
        "RUBYOPT",
        "PERL5OPT",
    };

    private static readonly string[] DangerousBatchEnvironmentPrefixes =
    [
        "LD_",
        "DYLD_",
        "CORECLR_",
        "COMPLUS_",
        "PIP_",
        "GIT_",
    ];

    internal static bool IsCredentialEnvironmentName(string name, string? value = null)
        => (name.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase) &&
            name is not "AWS_REGION" and not "AWS_DEFAULT_REGION" and not "AWS_EC2_METADATA_DISABLED" &&
            !(string.Equals(name, "AWS_NO_SIGN_REQUEST", StringComparison.OrdinalIgnoreCase)
              && string.Equals(value?.Trim(), "YES", StringComparison.OrdinalIgnoreCase))) ||
            name.StartsWith("AZURE_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("GOOGLE_", StringComparison.OrdinalIgnoreCase) ||
            name is "CLOUDSDK_CONFIG";

    internal static bool IsDangerousGpuEnvironmentName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (DangerousBatchEnvironmentNames.Contains(name))
        {
            return true;
        }

        foreach (var prefix in DangerousBatchEnvironmentPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<AwsBatchJobState?> DescribeJobAsync(
        string jobId,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        using var client = CreateClient(region, serviceUrl);
        var response = await client.DescribeJobsAsync(
            new DescribeJobsRequest { Jobs = [jobId] },
            cancellationToken).ConfigureAwait(false);

        var detail = response.Jobs?.FirstOrDefault();
        return detail == null ? null : BuildJobState(detail);
    }

    internal static AwsBatchJobState BuildJobState(JobDetail detail)
    {
        var latestAttempt = detail.Attempts?.LastOrDefault(attempt =>
            attempt.Container?.ExitCode != null
            || !string.IsNullOrWhiteSpace(attempt.Container?.Reason)
            || !string.IsNullOrWhiteSpace(attempt.StatusReason));
        var latestExitCode = detail.Attempts?
            .Where(attempt => attempt.Container?.ExitCode != null)
            .Select(attempt => (int?)attempt.Container.ExitCode)
            .LastOrDefault();
        var containerReason = !string.IsNullOrWhiteSpace(latestAttempt?.Container?.Reason)
            ? latestAttempt.Container.Reason
            : latestAttempt?.StatusReason;
        var logStreamName = latestAttempt?.Container?.LogStreamName
            ?? detail.Attempts?.LastOrDefault()?.Container?.LogStreamName
            ?? detail.Container?.LogStreamName;

        return new AwsBatchJobState
        {
            JobId = detail.JobId,
            JobArn = detail.JobArn,
            Status = detail.Status?.Value,
            StatusReason = detail.StatusReason,
            ContainerReason = containerReason,
            ExitCode = latestExitCode,
            LogStreamName = logStreamName,
            AttemptCount = detail.Attempts is { Count: > 0 } ? detail.Attempts.Count : null,
            ObservedRunSeconds = ComputeObservedRunSeconds(detail),
        };
    }

    private static double? ComputeObservedRunSeconds(JobDetail detail)
    {
        if (detail.Attempts is { Count: > 0 } attempts)
        {
            long totalMs = 0;
            var hasCompletedAttempt = false;
            foreach (var attempt in attempts)
            {
                if (attempt.StartedAt is > 0 && attempt.StoppedAt is > 0 && attempt.StoppedAt > attempt.StartedAt)
                {
                    totalMs += attempt.StoppedAt.Value - attempt.StartedAt.Value;
                    hasCompletedAttempt = true;
                }
            }

            if (hasCompletedAttempt)
            {
                return totalMs / 1000d;
            }
        }

        if (detail.StartedAt is > 0 && detail.StoppedAt is > 0 && detail.StoppedAt > detail.StartedAt)
        {
            return (detail.StoppedAt.Value - detail.StartedAt.Value) / 1000d;
        }

        return null;
    }

    public async Task<IReadOnlyList<AwsBatchJobState>> ListJobsByNameAsync(
        string jobQueue,
        string jobName,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobQueue);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobName);

        using var client = CreateClient(region, serviceUrl);
        var states = new List<AwsBatchJobState>();
        string? nextToken = null;

        // ListJobs is paginated. The sole consumer reads the newest match, but a busy queue can push
        // recent jobs past the first page, so walk every page (NextToken) until exhausted rather than
        // silently truncating to the first response.
        do
        {
            var response = await client.ListJobsAsync(
                new ListJobsRequest
                {
                    JobQueue = jobQueue,
                    NextToken = nextToken,
                    Filters =
                    [
                        new Amazon.Batch.Model.KeyValuesPair
                        {
                            Name = "JOB_NAME",
                            Values = [jobName]
                        }
                    ]
                },
                cancellationToken).ConfigureAwait(false);

            if (response.JobSummaryList is { Count: > 0 } summaries)
            {
                foreach (var summary in summaries)
                {
                    states.Add(new AwsBatchJobState
                    {
                        JobId = summary.JobId,
                        JobArn = summary.JobArn,
                        Status = summary.Status?.Value,
                        StatusReason = summary.StatusReason,
                        ContainerReason = summary.Container?.Reason,
                        ExitCode = summary.Container?.ExitCode
                    });
                }
            }

            nextToken = response.NextToken;
        }
        while (!string.IsNullOrEmpty(nextToken));

        return states.Count == 0 ? Array.Empty<AwsBatchJobState>() : states;
    }

    public async Task CancelJobAsync(
        string jobId,
        string reason,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        using var client = CreateClient(region, serviceUrl);
        await client.CancelJobAsync(
            new CancelJobRequest
            {
                JobId = jobId,
                Reason = reason ?? "Cancelled by Honua control plane"
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task TerminateJobAsync(
        string jobId,
        string reason,
        string? region,
        string? serviceUrl = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        using var client = CreateClient(region, serviceUrl);
        await client.TerminateJobAsync(
            new TerminateJobRequest
            {
                JobId = jobId,
                Reason = reason ?? "Terminated by Honua control plane"
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static ContainerOverrides BuildContainerOverrides(AwsBatchJobSubmission submission)
    {
        var overrides = new ContainerOverrides();

        if (submission.EnvironmentOverrides.Count > 0)
        {
            overrides.Environment = submission.EnvironmentOverrides
                .Select(entry => new Amazon.Batch.Model.KeyValuePair { Name = entry.Name, Value = entry.Value })
                .ToList();
        }

        var resourceRequirements = new List<ResourceRequirement>();
        if (submission.Vcpus.HasValue && submission.Vcpus.Value > 0)
        {
            resourceRequirements.Add(new ResourceRequirement
            {
                Type = ResourceType.VCPU,
                Value = submission.Vcpus.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
        }

        if (submission.MemoryMib.HasValue && submission.MemoryMib.Value > 0)
        {
            resourceRequirements.Add(new ResourceRequirement
            {
                Type = ResourceType.MEMORY,
                Value = submission.MemoryMib.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
        }

        if (submission.GpuCount.HasValue && submission.GpuCount.Value > 0)
        {
            resourceRequirements.Add(new ResourceRequirement
            {
                Type = ResourceType.GPU,
                Value = submission.GpuCount.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
        }

        if (resourceRequirements.Count > 0)
        {
            overrides.ResourceRequirements = resourceRequirements;
        }

        return overrides;
    }

    // Visible for testing. Applies an opt-in, config-driven ServiceURL override (for example a
    // LocalStack Pro Batch endpoint, or a real-cloud test endpoint) when supplied; when unset the
    // client uses the default regional endpoint, keeping production behaviour unchanged. AWS Batch
    // emulation is a LocalStack Pro feature, so this override is primarily for paid/real coverage.
    internal static AmazonBatchClient CreateClient(string? region, string? serviceUrl, bool submitting = false)
    {
        if (!string.IsNullOrWhiteSpace(serviceUrl) && ValidateServiceUrl(serviceUrl) is { } serviceUrlError)
        {
            throw new ArgumentException($"AWS Batch service URL {serviceUrlError}", nameof(serviceUrl));
        }

        var config = new AmazonBatchConfig();
        if (submitting)
        {
            config.MaxErrorRetry = 0;
        }

        // An explicit endpoint takes precedence for the request URL while the region (when set)
        // stays the SigV4 signing region. Unset = default regional endpoint.
        AwsClientEndpoint.Apply(config, region, serviceUrl);

        return new AmazonBatchClient(config);
    }

    // Signed requests carry the job's environment overrides, so the endpoint must be an AWS Batch
    // service host (regional, FIPS or interface VPC endpoint), not any host under amazonaws.com.
    internal static string? ValidateServiceUrl(string serviceUrl)
        => ProviderEndpointPolicy.Validate(serviceUrl, ServiceHostSuffixes)
            ?? (IsLoopbackOrBatchHost(serviceUrl) ? null : "host must be an AWS Batch service endpoint.");

    private static bool IsLoopbackOrBatchHost(string serviceUrl)
        => Uri.TryCreate(serviceUrl.Trim(), UriKind.Absolute, out var uri)
            && (uri.IsLoopback || BatchServiceHost().IsMatch(uri.IdnHost.TrimEnd('.')));

    [GeneratedRegex(
        @"^(?:fips\.)?batch(?:-fips)?\.[a-z0-9-]+\.amazonaws\.com(?:\.cn)?$|^[a-z0-9-]+\.batch\.[a-z0-9-]+\.vpce\.amazonaws\.com(?:\.cn)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BatchServiceHost();
}
