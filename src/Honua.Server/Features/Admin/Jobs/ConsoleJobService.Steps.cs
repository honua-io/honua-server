// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing.CustomCode;

namespace Honua.Server.Features.Admin.Jobs;

// Step text is redacted for credentials and paths, and that redaction is not a general support-bundle sanitizer.
internal sealed partial class ConsoleJobService
{
    // Metadata keys an executor / the GP devkit may persist onto an execution-log
    // entry to carry the per-step command line. Surfaced (sanitized) as the step's
    // Command so the console renders it once the devkit begins recording it.
    private static readonly string[] CommandMetadataKeys =
    [
        "gdal.command",
        "command",
        "commandLine",
        "gdalCommand",
        "toolCommand"
    ];

    public async Task<ConsoleJobStepsResponse?> GetStepsAsync(
        HttpContext context,
        string jobId,
        CancellationToken cancellationToken)
    {
        var job = await GetAuthorizedJobAsync(context, jobId, cancellationToken).ConfigureAwait(false);
        if (job == null)
        {
            return null;
        }

        var logStore = serviceProvider.GetService<IExecutionLogStore>();
        if (logStore == null)
        {
            return new ConsoleJobStepsResponse
            {
                JobId = job.OperationId,
                CorrelationId = job.Audit.CorrelationId,
                State = "unavailable",
                Steps = Array.Empty<ConsoleJobStep>()
            };
        }

        const int stepLimit = 500;
        var tail = await logStore.TailAsync(job.OperationId, stepLimit, cancellationToken).ConfigureAwait(false);
        var entries = tail.Items.ToArray();
        var ordinalOffset = Math.Max(0, tail.TotalCount - entries.Length);

        var workspace = await ResolveWorkspaceAsync(job.OperationId, cancellationToken).ConfigureAwait(false);
        var artifactSummary = await BuildStepArtifactSummaryAsync(job, cancellationToken).ConfigureAwait(false);

        var steps = new ConsoleJobStep[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            var isLast = i == entries.Length - 1;
            // A step's end is bounded by the next entry's timestamp (it ran until the next
            // logged event); the final step's end is the job's terminal time when known.
            var nextTimestamp = isLast ? job.CompletedAt : entries[i + 1].Timestamp;
            steps[i] = MapStep(job, entries[i], isLast ? null : entries[i + 1], ordinalOffset + i, workspace, artifactSummary, isLast, nextTimestamp);
        }

        if (!await IsOperatorViewAsync(context.User, job, cancellationToken).ConfigureAwait(false))
        {
            steps = WithholdLostAttemptWorker(steps);
        }

        return new ConsoleJobStepsResponse
        {
            JobId = job.OperationId,
            CorrelationId = job.Audit.CorrelationId,
            State = "available",
            TotalCount = tail.TotalCount,
            Truncated = tail.TotalCount > entries.Length,
            DroppedCount = tail.DroppedCount,
            Steps = IncludesFileLinks(context.User) ? steps : WithoutFileLinks(steps)
        };
    }

    private static ConsoleJobStep MapStep(
        ExecutionJobRecord job,
        ExecutionLogEntry entry,
        ExecutionLogEntry? next,
        int ordinal,
        string? workspace,
        ConsoleJobStepArtifact[]? artifactSummary,
        bool isLast,
        DateTimeOffset? completedAt)
    {
        // A harness-forwarded event (honua.gp.events/v1) carries the producer's monotonic
        // clock, so the gap to the next event is a measured duration. Everything else is
        // inferred from log timestamps and labelled as such.
        var measured = HarnessEvents.MeasuredDurationMs(entry, next);
        var duration = measured ?? (completedAt.HasValue && completedAt.Value >= entry.Timestamp
            ? (long?)(completedAt.Value - entry.Timestamp).TotalMilliseconds
            : null);

        return new ConsoleJobStep
        {
            Ordinal = ordinal,
            Phase = WorkspacePathSanitizer.SanitizeForClient(
                string.IsNullOrWhiteSpace(entry.Phase)
                    ? (string.IsNullOrWhiteSpace(job.CurrentPhase) ? job.Status.ToString() : job.CurrentPhase)
                    : entry.Phase, workspace),
            Status = entry.Level == ExecutionLogLevel.Error
                ? ExecutionJobStatus.Failed.ToString()
                : entry.Level.ToString(),
            StartedAt = entry.Timestamp,
            CompletedAt = completedAt,
            DurationMs = duration,
            TimingSource = measured is null ? "inferred" : "measured",
            Message = WorkspacePathSanitizer.SanitizeForClient(entry.Message, workspace),
            Command = ExtractSanitizedCommand(entry, workspace),
            Artifacts = isLast ? artifactSummary : null,
            Metadata = SanitizeStepMetadata(entry.Metadata, workspace)
        };
    }

    private static string? ExtractSanitizedCommand(ExecutionLogEntry entry, string? workspace)
    {
        if (entry.Metadata == null)
        {
            return null;
        }

        string? command = null;
        var keyIndex = 0;
        while (keyIndex < CommandMetadataKeys.Length)
        {
            if (entry.Metadata.TryGetValue(CommandMetadataKeys[keyIndex], out var value) &&
                !string.IsNullOrWhiteSpace(value))
            {
                command = value;
                break;
            }

            keyIndex++;
        }

        return command is null
            ? null
            : WorkspacePathSanitizer.SanitizeForClient(command, workspace);
    }

    private static Dictionary<string, string>? SanitizeStepMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        string? workspace)
    {
        if (metadata == null || metadata.Count == 0)
        {
            return null;
        }

        var sanitized = new Dictionary<string, string>(metadata.Count, StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
        {
            // Command keys are surfaced via the dedicated Command field; keep them out of
            // the generic metadata bag to avoid duplicating the (already sanitized) command.
            if (Array.IndexOf(CommandMetadataKeys, key) >= 0)
            {
                continue;
            }

            if (ContainsSecretToken(key))
            {
                continue;
            }

            sanitized[key] = WorkspacePathSanitizer.SanitizeForClient(value, workspace);
        }

        return sanitized.Count == 0 ? null : sanitized;
    }

    private async Task<ConsoleJobStepArtifact[]?> BuildStepArtifactSummaryAsync(
        ExecutionJobRecord job,
        CancellationToken cancellationToken)
    {
        if (job.ArtifactReferences.Count == 0)
        {
            return null;
        }

        var artifactStore = serviceProvider.GetService<IArtifactStore>();
        var summary = new List<ConsoleJobStepArtifact>(job.ArtifactReferences.Count);

        foreach (var reference in job.ArtifactReferences)
        {
            if (artifactStore == null)
            {
                summary.Add(new ConsoleJobStepArtifact { Label = ClientLabel(reference) });
                continue;
            }

            try
            {
                var artifact = await artifactStore.GetAsync(reference, cancellationToken).ConfigureAwait(false);
                summary.Add(artifact == null
                    ? new ConsoleJobStepArtifact { Label = ClientLabel(reference) }
                    : new ConsoleJobStepArtifact
                    {
                        Label = string.IsNullOrWhiteSpace(artifact.Label) ? SafeArtifactIdentifier(artifact.ArtifactId) : artifact.Label,
                        Kind = artifact.Kind.ToString(),
                        SizeBytes = artifact.SizeBytes
                    });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ArtifactLookupFailed(logger, SafeArtifactIdentifier(reference), ex);
                summary.Add(new ConsoleJobStepArtifact { Label = ClientLabel(reference) });
            }
        }

        return summary.Count == 0 ? null : summary.ToArray();
    }

    private const string StagedFeatureResultLabel = "Staged feature result";

    // A staged feature stream reference names internal storage objects, so it is never shown as a label.
    private static string ClientLabel(string reference)
        => Honua.Geoprocessing.Execution.FeatureStreamArtifact.IsStreamReference(reference)
            ? StagedFeatureResultLabel
            : SafeArtifactIdentifier(reference);

    // The per-job scratch workspace path (`<scratchRoot>/<operationId>`) is not stored on
    // the durable job record exposed over HTTP, so we cannot always reconstruct the exact
    // string. We derive the operationId-bearing tail as a best-effort hint for the targeted
    // <scratch> replacement; the defensive absolute-path sweep in SanitizeForClient catches
    // any residual path regardless. Returns null when no targeted hint is available.
    private static Task<string?> ResolveWorkspaceAsync(string operationId, CancellationToken cancellationToken)
    {
        _ = operationId;
        _ = cancellationToken;
        // No durable workspace path is available on the job record; rely on the defensive
        // absolute-path redaction. A future devkit change that persists the workspace path
        // onto job metadata can populate a targeted replacement here.
        return Task.FromResult<string?>(null);
    }
}
