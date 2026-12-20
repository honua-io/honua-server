// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json.Nodes;
using Honua.Geoprocessing.Diagnostics;

namespace Honua.Server.Features.Admin.Jobs;

// Options controlling envelope wrapping and optional authorized input export for a diagnostic bundle.
internal sealed record GpDiagnosticBundleExportOptions
{
    public string? BundleJson { get; init; }

    public string? ContentClassification { get; init; }

    public bool RedactionAcknowledged { get; init; }

    public bool ShareWithSupport { get; init; }

    public string? GrantedBy { get; init; }

    public GpDiagnosticInputExportRequest? InputExport { get; init; }

    public IReadOnlyList<GpDiagnosticInputDraft>? Inputs { get; init; }
}

internal static class GpDiagnosticBundleExporter
{
    private const string DefaultContentClassification = "internal";
    private const string DefaultEnvelopePath = "/api/v1/admin/jobs/{jobId}/diagnostics";

    public static GpDiagnosticBundleDocument Export(
        ConsoleJobDiagnostics projection,
        GpDiagnosticBundleExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(projection);
        var effective = options ?? new GpDiagnosticBundleExportOptions();

        var envelopeJson = string.IsNullOrWhiteSpace(effective.BundleJson)
            ? BuildDefaultEnvelopeJson(effective)
            : effective.BundleJson;

        var document = GpDiagnosticBundleDocument.Parse(envelopeJson);
        return document.WithEvidence(ToDraft(projection, effective.Inputs), effective.InputExport);
    }

    internal static string BuildDefaultEnvelopeJson(GpDiagnosticBundleExportOptions options)
    {
        var consent = new JsonObject
        {
            ["redactionAcknowledged"] = options.RedactionAcknowledged,
            ["shareWithSupport"] = options.ShareWithSupport,
        };

        var redactedGranter = GpDiagnosticRedactor.RedactIdentity(options.GrantedBy);
        if (redactedGranter is not null
            && !string.Equals(redactedGranter, GpDiagnosticRedactor.Redacted, StringComparison.Ordinal))
        {
            consent["grantedBy"] = redactedGranter;
        }

        var classification = string.IsNullOrWhiteSpace(options.ContentClassification)
            ? DefaultContentClassification
            : options.ContentClassification.Trim();

        var envelopes = new JsonArray();
        envelopes.Add((JsonNode)new JsonObject
        {
            ["method"] = "GET",
            ["normalizedPath"] = DefaultEnvelopePath,
        });

        var envelope = new JsonObject
        {
            ["schemaVersion"] = GpDiagnosticBundleDocument.SchemaVersionValue,
            ["contentClassification"] = classification,
            ["consent"] = consent,
            ["envelopes"] = envelopes,
        };

        return envelope.ToJsonString();
    }

    private static GpDiagnosticEvidenceDraft ToDraft(
        ConsoleJobDiagnostics projection,
        IReadOnlyList<GpDiagnosticInputDraft>? inputs)
    {
        var release = projection.Release;
        return new GpDiagnosticEvidenceDraft
        {
            JobId = projection.JobId,
            CorrelationId = projection.CorrelationId,
            TraceId = projection.TraceId,
            ReleaseState = release.State,
            SourceRepository = release.SourceRepository,
            SourceRef = release.SourceRef,
            WorkflowVersion = release.WorkflowVersion,
            ProcessRelease = release.ProcessRelease ?? release.ProcessVersion,
            LockDigest = release.LockDigest,
            Missing = release.Missing,
            ServerVersion = release.ServerVersion,
            Runtime = release.Runtime,
            WorkerImage = release.WorkerImage,
            Entrypoint = release.Entrypoint,
            DependencyLockDigest = release.DependencyLockDigest,
            Dependencies = BuildDependencies(release),
            ErrorMessage = projection.Failure?.Message,
            ErrorClassification = projection.Failure?.Classification,
            ErrorPhase = projection.Failure?.Phase,
            StepOrdinal = projection.Failure?.StepOrdinal,
            ErrorCode = projection.Failure?.ErrorCode,
            NativeExitCode = projection.Failure?.NativeExitCode,
            StderrExcerpt = projection.Failure?.StderrExcerpt,
            EventsTruncated = projection.Events.Truncated,
            Events = BuildEvents(projection.Events.Items),
            ArtifactsState = projection.Artifacts.State,
            Artifacts = BuildArtifacts(projection.Artifacts.Items),
            Inputs = inputs?.ToArray() ?? ResourceInputs(projection),
            Notes = BuildNotes(projection.Evidence),
        };
    }

    private static string[] BuildNotes(ConsoleJobDiagnosticEvidence evidence)
        => evidence.Missing.Concat(evidence.Truncated).Concat(evidence.Notes).ToArray();

    private static List<GpDiagnosticDependencyDraft> BuildDependencies(ConsoleJobDiagnosticRelease release)
    {
        var dependencies = new List<GpDiagnosticDependencyDraft>();
        if (!string.IsNullOrWhiteSpace(release.DependencyManifest))
        {
            dependencies.Add(new GpDiagnosticDependencyDraft
            {
                Name = "manifest",
                Version = release.DependencyManifest,
            });
        }

        foreach (var definition in release.ProcessDefinitions)
        {
            if (!string.IsNullOrWhiteSpace(definition))
            {
                dependencies.Add(new GpDiagnosticDependencyDraft { Name = definition });
            }
        }

        return dependencies;
    }

    private static List<GpDiagnosticEventDraft> BuildEvents(ConsoleJobLogEntry[] entries)
    {
        var events = new List<GpDiagnosticEventDraft>(entries.Length);
        foreach (var entry in entries)
        {
            events.Add(new GpDiagnosticEventDraft
            {
                Timestamp = entry.Timestamp,
                Level = entry.Level,
                Phase = entry.Phase,
                Message = entry.Message,
                Attributes = BuildAttributes(entry.Metadata),
            });
        }

        return events;
    }

    private static List<GpDiagnosticAttributeDraft> BuildAttributes(Dictionary<string, string>? metadata)
    {
        if (metadata is null)
        {
            return [];
        }

        var attributes = new List<GpDiagnosticAttributeDraft>(metadata.Count);
        foreach (var pair in metadata)
        {
            attributes.Add(new GpDiagnosticAttributeDraft { Name = pair.Key, Value = pair.Value });
        }

        return attributes;
    }

    private static GpDiagnosticArtifactDraft[] BuildArtifacts(ConsoleJobArtifact[] items)
        => items.Select(static artifact => new GpDiagnosticArtifactDraft
        {
            Id = artifact.ArtifactId,
            Kind = artifact.Kind,
            Availability = artifact.Availability,
            Label = artifact.Label,
            ByteSize = artifact.SizeBytes,
        }).ToArray();

    private static GpDiagnosticInputDraft[] ResourceInputs(ConsoleJobDiagnostics projection)
    {
        var inputs = new List<GpDiagnosticInputDraft>();
        var index = 0;
        foreach (var reference in projection.Identity.ResourceRefs)
        {
            if (string.IsNullOrWhiteSpace(reference))
            {
                continue;
            }

            inputs.Add(new GpDiagnosticInputDraft
            {
                Id = string.Create(CultureInfo.InvariantCulture, $"resource-{index}"),
                Role = "resource-ref",
                Reference = reference,
            });
            index++;
        }

        return inputs.ToArray();
    }
}
