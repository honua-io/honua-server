// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Validation;

namespace Honua.ControlPlane;

internal sealed class ControlPlaneOptions
{
    public const string SectionName = "ControlPlane";

    public List<DeployTargetOptions> DeployTargets { get; set; } = [];

    public List<ExecutionWorkloadOptions> ExecutionWorkloads { get; set; } = [];

    public List<DeployTelemetryConnectionOptions> TelemetryConnections { get; set; } = [];

    public AzureBatchExecutionOptions AzureBatch { get; set; } = new();

    public PlatformReleaseOptions PlatformRelease { get; set; } = new();

    // Off by default: serving telemetry alone never changes the catalog. When off, a regressed
    // activation is reported and its watch ends; when on, rollbacks that change access are still refused.
    public bool AutomaticCatalogRollback { get; set; }

    // Single-host batch backends fail closed on serverless, or on multi-node without a shared work directory.
    public SubstrateOptions Substrate { get; set; } = new();
}

internal sealed class SubstrateOptions
{
    public BatchComputeSubstrateProfile Profile { get; set; } = BatchComputeSubstrateProfile.SingleHost;

    public bool SharedWorkDir { get; set; }

    public bool AutoDetectServerless { get; set; } = true;
}

internal sealed class PlatformReleaseOptions
{
    public string Version { get; set; } = string.Empty;

    public string? ServingArtifactReference { get; set; }

    public List<PlatformReleaseWorkerImageOptions> Workers { get; set; } = [];

    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Version) &&
        string.IsNullOrWhiteSpace(ServingArtifactReference) &&
        Workers.Count == 0;

    public PlatformReleaseDefinition? ToDefinition()
    {
        if (IsEmpty)
        {
            return null;
        }

        return new PlatformReleaseDefinition
        {
            Version = Version.Trim(),
            ServingArtifactReference = string.IsNullOrWhiteSpace(ServingArtifactReference)
                ? null
                : ServingArtifactReference.Trim(),
            Workers = Workers
                .Select(worker => new PlatformReleaseWorkerImage
                {
                    RuntimeProfile = string.IsNullOrWhiteSpace(worker.RuntimeProfile)
                        ? null
                        : worker.RuntimeProfile.Trim(),
                    ArtifactReference = worker.ArtifactReference?.Trim() ?? string.Empty
                })
                .ToArray()
        };
    }
}

internal sealed class PlatformReleaseWorkerImageOptions
{
    public string? RuntimeProfile { get; set; }

    public string ArtifactReference { get; set; } = string.Empty;
}

internal sealed class AzureBatchExecutionOptions
{
    // Unlisted images are treated as v1 workers, and image identities are dictionary values because tags contain configuration-path delimiters.
    public List<WorkerImageContractOptions> ImageContracts { get; set; } = [];
}

internal sealed class WorkerImageContractOptions
{
    public string Image { get; set; } = string.Empty;

    public int MaxSupportedContractVersion { get; set; } = 1;
}

internal sealed class DeployTargetOptions
{
    public string TargetId { get; set; } = string.Empty;

    public DeployTargetKind TargetKind { get; set; }

    public string Backend { get; set; } = string.Empty;

    public string Environment { get; set; } = string.Empty;

    public string TargetName { get; set; } = string.Empty;

    public string? ArtifactReference { get; set; }

    public string? RuntimeProfile { get; set; }

    public bool RequiresApproval { get; set; }

    public bool RequiresOutOfBandMigrations { get; set; }

    public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.Ordinal);

    public List<ConfigurationParameterEntryOptions> ParameterEntries { get; set; } = [];
}

internal sealed class DeployTelemetryConnectionOptions
{
    public string ConnectionId { get; set; } = string.Empty;

    public string Provider { get; set; } = "prometheus";

    public string BaseUrl { get; set; } = string.Empty;

    public string QueryPath { get; set; } = "/api/v1/query";

    public string? AuthHeaderName { get; set; }

    public string? AuthHeaderValue { get; set; }

    public string? Region { get; set; }

    public int TimeoutSeconds { get; set; } = 10;

    public bool AllowPrivateNetworks { get; set; }
}

internal sealed class ExecutionWorkloadOptions
{
    public string WorkloadId { get; set; } = string.Empty;

    public BatchComputeTargetKind TargetKind { get; set; }

    public string Backend { get; set; } = string.Empty;

    public ExecutionJobKind Kind { get; set; } = ExecutionJobKind.Geoprocessing;

    public string WorkloadName { get; set; } = string.Empty;

    public string? ArtifactReference { get; set; }

    public string? RuntimeProfile { get; set; }

    // The contract is raised only when the payload needs a newer worker, so the dispatcher can refuse a backend whose workers cannot run it.
    public int ContractVersion { get; set; } = 1;

    public Dictionary<string, string> Parameters { get; set; } = new(StringComparer.Ordinal);

    public List<ConfigurationParameterEntryOptions> ParameterEntries { get; set; } = [];
}

internal sealed class ConfigurationParameterEntryOptions
{
    public string Key { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;
}

internal sealed class ControlPlaneOptionsValidator : OptionsValidator<ControlPlaneOptions>
{
    // This literal stays in lockstep with the geoprocessing runtime-profile constant so the validator does not reference that internal type.
    private const string CustomCodeRuntimeProfile = "custom-code";

    // The AWS Batch name is a literal so this validator does not reference the optionally excluded Honua.Aws assembly.
    private static readonly Dictionary<string, BatchComputeTargetKind> BuiltInBatchBackendTargetKinds = new(StringComparer.Ordinal)
    {
        [LocalBatchComputeBackend.BackendId] = BatchComputeTargetKind.LocalProcess,
        [LocalProcessPoolBatchComputeBackend.AdapterBackendName] = BatchComputeTargetKind.LocalProcess,
        [AzureBatchComputeBackend.BackendIdentifier] = BatchComputeTargetKind.AzureBatch,
        ["honua-aws-batch"] = BatchComputeTargetKind.AwsBatch,
    };

    protected override void ValidateOptions(ControlPlaneOptions options, List<string> failures)
    {
        ValidateCustomCodeWorkloadsAreBatchOnly(options.ExecutionWorkloads, failures);
        ValidateWorkloadTargetKindsMatchBackends(options.ExecutionWorkloads, failures);

        ValidateTargetKinds(options, failures);

        PlatformReleaseValidation.Validate(
            options.PlatformRelease.ToDefinition(),
            $"{ControlPlaneOptions.SectionName}:PlatformRelease",
            failures);

        var connectionIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < options.TelemetryConnections.Count; i++)
        {
            var connection = options.TelemetryConnections[i];
            var propertyPrefix = $"ControlPlane:TelemetryConnections:{i}";

            if (string.IsNullOrWhiteSpace(connection.ConnectionId))
            {
                failures.Add($"{propertyPrefix}:ConnectionId cannot be empty");
            }
            else if (!connectionIds.Add(connection.ConnectionId.Trim()))
            {
                failures.Add($"{propertyPrefix}:ConnectionId '{connection.ConnectionId}' must be unique");
            }

            if (string.IsNullOrWhiteSpace(connection.Provider))
            {
                failures.Add($"{propertyPrefix}:Provider cannot be empty");
            }

            var baseUrlValidation = OutboundHttpUrlValidator.ValidateConfiguration(
                connection.BaseUrl,
                connection.AllowPrivateNetworks);
            if (!baseUrlValidation.IsValid)
            {
                failures.Add($"{propertyPrefix}:BaseUrl {baseUrlValidation.ErrorMessage ?? "must be a valid HTTPS URL."}");
            }

            if (!ControlPlaneTelemetryConnectionValidation.TryNormalizeQueryPath(
                    connection.QueryPath,
                    out _,
                    out var queryPathError))
            {
                failures.Add($"{propertyPrefix}:QueryPath {queryPathError}");
            }

            if (!ControlPlaneTelemetryConnectionValidation.TryNormalizeAuthHeader(
                    connection.AuthHeaderName,
                    connection.AuthHeaderValue,
                    out _,
                    out _,
                    out var authHeaderError))
            {
                failures.Add($"{propertyPrefix}:{authHeaderError}");
            }

            if (connection.TimeoutSeconds <= 0)
            {
                failures.Add($"{propertyPrefix}:TimeoutSeconds must be greater than 0.");
            }
        }
    }

    // Custom geoprocessing code may target only the AWS Batch backend family, and any other substrate fails startup.
    private static void ValidateCustomCodeWorkloadsAreBatchOnly(
        List<ExecutionWorkloadOptions> workloads,
        List<string> failures)
    {
        for (var i = 0; i < workloads.Count; i++)
        {
            var workload = workloads[i];
            if (!string.Equals(workload.RuntimeProfile?.Trim(), CustomCodeRuntimeProfile, StringComparison.Ordinal))
            {
                continue;
            }

            if (workload.TargetKind != BatchComputeTargetKind.AwsBatch)
            {
                failures.Add(
                    $"ControlPlane:ExecutionWorkloads:{i} (WorkloadId '{workload.WorkloadId}') declares the "
                    + $"'{CustomCodeRuntimeProfile}' runtime profile with TargetKind '{workload.TargetKind}', but "
                    + "custom-code (custom geoprocessing tool) execution is AWS-Batch-only: untrusted operator "
                    + "code must run only in an isolated cloud-managed AWS Batch container, never on-host with "
                    + "honua-server. Set TargetKind='AwsBatch' (Backend='honua-aws-batch') or remove the workload. "
                    + "See ADR-0063 (custom-code execution is AWS-Batch-only).");
            }
        }
    }

    // A backend runs exactly one target kind, so a workload pairing it with another kind is silently dropped
    // and every job routed to it fails. Configuration arrays merge by index, so an entry set from environment
    // variables inherits any field it omits from the image default at the same index.
    private static void ValidateWorkloadTargetKindsMatchBackends(
        List<ExecutionWorkloadOptions> workloads,
        List<string> failures)
    {
        for (var i = 0; i < workloads.Count; i++)
        {
            var workload = workloads[i];
            if (string.IsNullOrWhiteSpace(workload.WorkloadId)
                || workload.Backend is not { } backend
                || !BuiltInBatchBackendTargetKinds.TryGetValue(backend.Trim(), out var backendTargetKind)
                || backendTargetKind == workload.TargetKind)
            {
                continue;
            }

            failures.Add(
                $"ControlPlane:ExecutionWorkloads:{i} (WorkloadId '{workload.WorkloadId}') uses Backend '{backend.Trim()}', "
                + $"which runs TargetKind '{backendTargetKind}', but has TargetKind '{workload.TargetKind}'. Workload entries "
                + "merge by array index across appsettings.json and environment variables, so an entry can inherit "
                + $"TargetKind from the default at the same index: set ControlPlane__ExecutionWorkloads__{i}__TargetKind "
                + $"to '{backendTargetKind}'.");
        }
    }

    private static void ValidateTargetKinds(ControlPlaneOptions options, List<string> failures)
    {
        for (var i = 0; i < options.DeployTargets.Count; i++)
        {
            if (!Enum.IsDefined(options.DeployTargets[i].TargetKind))
            {
                failures.Add($"ControlPlane:DeployTargets:{i}:TargetKind must name a supported deploy target.");
            }
        }

        for (var i = 0; i < options.ExecutionWorkloads.Count; i++)
        {
            if (!Enum.IsDefined(options.ExecutionWorkloads[i].TargetKind))
            {
                failures.Add($"ControlPlane:ExecutionWorkloads:{i}:TargetKind must name a supported batch target.");
            }
        }
    }
}

internal static class ControlPlaneTelemetryConnectionValidation
{
    private static readonly HashSet<string> DisallowedAuthHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection",
        "Content-Length",
        "Cookie",
        "Forwarded",
        "Host",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "Set-Cookie",
        "TE",
        "Transfer-Encoding",
        "Upgrade",
        "Via",
        "X-Forwarded-For",
        "X-Forwarded-Host",
        "X-Forwarded-Proto"
    };

    public static bool TryNormalizeQueryPath(
        string? queryPath,
        out string normalizedPath,
        out string? errorMessage)
    {
        normalizedPath = string.IsNullOrWhiteSpace(queryPath) ? "/api/v1/query" : queryPath.Trim();
        errorMessage = null;

        if (normalizedPath.Contains('\r') || normalizedPath.Contains('\n'))
        {
            errorMessage = "must not contain control characters.";
            return false;
        }

        if (normalizedPath.StartsWith("//", StringComparison.Ordinal))
        {
            errorMessage = "must not start with '//'.";
            return false;
        }

        if (normalizedPath.Contains("://", StringComparison.Ordinal))
        {
            errorMessage = "must be a relative path, not a full URL.";
            return false;
        }

        if (!normalizedPath.StartsWith('/'))
        {
            errorMessage = "must start with '/'.";
            return false;
        }

        if (normalizedPath.Contains('?') || normalizedPath.Contains('#'))
        {
            errorMessage = "must not include a query string or fragment.";
            return false;
        }

        return true;
    }

    public static bool TryNormalizeAuthHeader(
        string? headerName,
        string? headerValue,
        out string? normalizedName,
        out string? normalizedValue,
        out string? errorMessage)
    {
        normalizedName = null;
        normalizedValue = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(headerName) && string.IsNullOrWhiteSpace(headerValue))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(headerName) || string.IsNullOrWhiteSpace(headerValue))
        {
            errorMessage = "AuthHeaderName and AuthHeaderValue must be configured together.";
            return false;
        }

        normalizedName = headerName.Trim();
        normalizedValue = headerValue.Trim();

        if (!IsValidHttpHeaderName(normalizedName))
        {
            errorMessage = "AuthHeaderName must be a valid HTTP header name.";
            return false;
        }

        if (DisallowedAuthHeaderNames.Contains(normalizedName))
        {
            errorMessage = $"AuthHeaderName header '{normalizedName}' is not allowed.";
            return false;
        }

        if (ContainsInvalidHeaderValueCharacter(normalizedValue))
        {
            errorMessage = "AuthHeaderValue contains invalid control characters.";
            return false;
        }

        return true;
    }

    private static bool IsValidHttpHeaderName(string value)
    {
        return value.All(character =>
            char.IsAsciiLetterOrDigit(character) ||
            character is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~');
    }

    private static bool ContainsInvalidHeaderValueCharacter(string value)
    {
        return value.Any(character => (character < 0x20 && character != '\t') || character == 0x7f);
    }
}
