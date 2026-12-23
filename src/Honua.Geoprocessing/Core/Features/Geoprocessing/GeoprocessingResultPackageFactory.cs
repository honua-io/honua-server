// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Import.Domain;
using Honua.ControlPlane;
using Honua.Core.Features.Shared.Services;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.ProcessRelease;

namespace Honua.Geoprocessing;

internal static class GeoprocessingResultPackageFactory
{
    public static AnalysisResultPackage Create(ExecutionJobRecord job, IProcessCatalog processCatalog)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(processCatalog);

        if (!job.Status.IsTerminal())
        {
            throw new InvalidOperationException(
                $"Execution job '{job.OperationId}' is not terminal and cannot produce a result package.");
        }

        var built = job.Status == ExecutionJobStatus.Succeeded || job.CommittedEffectReferences.Count > 0
            ? BuildArtifacts(job, processCatalog)
            : [];
        ArtifactRef[] artifacts;
        if (job.Status != ExecutionJobStatus.Succeeded)
        {
            // Consume each committed receipt once: byte-identical legacy outputs
            // still occupy distinct artifact slots and must not all be exposed.
            var remainingCommitted = job.CommittedEffectReferences
                .GroupBy(reference => reference, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            artifacts = built.Where(entry =>
            {
                if (!remainingCommitted.TryGetValue(entry.RawReference, out var count) || count == 0)
                {
                    return false;
                }
                remainingCommitted[entry.RawReference] = count - 1;
                return true;
            }).Select(static entry => entry.Artifact).ToArray();
        }
        else
        {
            artifacts = built.Select(static entry => entry.Artifact).ToArray();
        }
        var committedSummary = job.CommittedEffectReferences.Count > 0
            ? " Sink effects committed; committed-effect receipts are retained." : string.Empty;
        var provenance = BuildProvenance(job, processCatalog, artifacts);

        return job.Status switch
        {
            ExecutionJobStatus.Succeeded => AnalysisResultPackage.CreateCompleted(
                CreateResultPackageId(job),
                new ResultSummary
                {
                    Title = $"Results for {ResolvePlanLabel(job)}",
                    Description = (artifacts.Length == 1
                        ? "Produced 1 artifact."
                        : $"Produced {artifacts.Length} artifacts.")
                        + (job.CancellationRequestedAt.HasValue ? committedSummary : string.Empty)
                },
                artifacts,
                [],
                provenance),
            ExecutionJobStatus.Failed => AnalysisResultPackage.CreateFailed(
                CreateResultPackageId(job),
                new ResultSummary
                {
                    Title = $"Job {ResolvePlanLabel(job)} failed",
                    Description = (job.ErrorMessage ?? "The geoprocessing job failed.") + committedSummary
                },
                [new GeoprocessingError
                {
                    Kind = GeoprocessingErrorKind.ExecutionFailed,
                    Message = job.ErrorMessage ?? "The geoprocessing job failed."
                }],
                provenance) with
            { Artifacts = artifacts },
            ExecutionJobStatus.Cancelled => new AnalysisResultPackage
            {
                ResultPackageId = CreateResultPackageId(job),
                Status = GeoprocessingWorkflowStatus.Cancelled,
                Summary = new ResultSummary
                {
                    Title = $"Job {ResolvePlanLabel(job)} cancelled",
                    Description = (job.ErrorMessage ?? "The geoprocessing job was cancelled.") + committedSummary
                },
                Provenance = provenance,
                Artifacts = artifacts,
                Errors =
                [
                    new GeoprocessingError
                    {
                        Kind = GeoprocessingErrorKind.Cancelled,
                        Message = job.ErrorMessage ?? "The geoprocessing job was cancelled."
                    }
                ]
            },
            _ => throw new InvalidOperationException(
                $"Execution job '{job.OperationId}' status '{job.Status}' is not supported for result packages.")
        };
    }

    public static string CreateResultPackageId(ExecutionJobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return $"{job.OperationId}:v{job.Version}";
    }

    private static (ArtifactRef Artifact, string RawReference)[] BuildArtifacts(
        ExecutionJobRecord job,
        IProcessCatalog processCatalog)
    {
        if (job.ArtifactReferences.Count == 0)
        {
            return [];
        }

        var outputKinds = ResolveOutputArtifactKinds(job, processCatalog);

        // Pre-scan available custom artifacts for this attempt to detect filename-stem collisions
        // (e.g. foo.tif vs foo.geojson) so every artifact receives a unique, non-colliding label.
        var stemCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var reference in job.ArtifactReferences)
        {
            if (CustomCodeArtifactDescriptor.TryParse(reference, out var desc)
                && desc is not null
                && !string.Equals(desc.Name, HarnessEvents.FileName, StringComparison.Ordinal)
                && string.Equals(desc.State, "available", StringComparison.Ordinal)
                && desc.Attempt == job.AttemptCount)
            {
                var stem = Path.GetFileNameWithoutExtension(desc.Name);
                stemCounts[stem] = stemCounts.TryGetValue(stem, out var existing) ? existing + 1 : 1;
            }
        }

        var claimedOutputSlots = new HashSet<int>();
        var artifacts = new List<(ArtifactRef Artifact, string RawReference)>(job.ArtifactReferences.Count);
        for (var index = 0; index < job.ArtifactReferences.Count; index++)
        {
            var reference = job.ArtifactReferences[index];
            if (CustomCodeArtifactDescriptor.TryParse(reference, out var customArtifact)
                && customArtifact is not null)
            {
                if (string.Equals(customArtifact.Name, HarnessEvents.FileName, StringComparison.Ordinal)
                    || !string.Equals(customArtifact.State, "available", StringComparison.Ordinal)
                    || customArtifact.Attempt != job.AttemptCount)
                {
                    continue;
                }

                var customKind = InferCustomArtifactKind(customArtifact.Name);
                var stem = Path.GetFileNameWithoutExtension(customArtifact.Name);
                var label = stemCounts.TryGetValue(stem, out var stemCount) && stemCount > 1
                    ? customArtifact.Name
                    : stem;

                var matchedSlot = ClaimMatchingOutputSlot(outputKinds, customKind, claimedOutputSlots);
                var customOutputName = matchedSlot >= 0
                    ? job.Spec.Parameters.GetValueOrDefault(
                            $"{GeoprocessingProtocolMetadataKeys.OutputNamePrefix}{matchedSlot}")
                        ?? job.Spec.Parameters.GetValueOrDefault(
                            $"{GeoprocessingProtocolMetadataKeys.GPServerOutputNamePrefix}{matchedSlot}")
                    : null;

                var customMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["name"] = customArtifact.Name,
                    ["sizeBytes"] = customArtifact.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["attempt"] = customArtifact.Attempt.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["customArtifact"] = "true",
                    ["objectKey"] = customArtifact.ObjectKey,
                    ["provider"] = customArtifact.Provider.ToString(),
                };
                if (!string.IsNullOrWhiteSpace(customArtifact.Sha256))
                {
                    customMeta["sha256"] = customArtifact.Sha256;
                }

                if (!string.IsNullOrWhiteSpace(customOutputName))
                {
                    customMeta[GeoprocessingProtocolMetadataKeys.GeoServicesOutputParameterMetadataKey] = customOutputName;
                }

                artifacts.Add((new ArtifactRef
                {
                    ArtifactId = $"{job.OperationId}:artifact:{artifacts.Count + 1}",
                    Kind = customKind,
                    Label = label,
                    Uri = customArtifact.ContentUrl,
                    ContentType = InferCustomArtifactContentType(customArtifact.Name, customArtifact.ContentType),
                    Metadata = customMeta,
                }, reference));
                continue;
            }

            var kind = index < outputKinds.Length ? outputKinds[index] : ArtifactKind.File;

            // Positional slot assignment assumes one published artifact per declared
            // output. A process that advertises ALTERNATIVE output shapes — e.g.
            // imagery.classify declares [Raster, FeatureLayer] because the backend
            // decides whether a scene yields a classification raster or detected
            // features — publishes fewer artifacts than it declares, so index 0
            // would label a GeoJSON result as the Raster/outputRaster slot and leave
            // the advertised feature slot unreachable. When that mismatch exists,
            // resolve the slot from the artifact's OWN media type instead, and use
            // the matching declared position for the output-name lookup so the
            // protocol adapters surface the name they advertised.
            var slotIndex = index;
            if (Execution.OutputSlotResolver.TryResolveAlternativeSlot(
                    reference, index, outputKinds, out var alternativeSlot, out var alternativeKind))
            {
                kind = alternativeKind;
                slotIndex = alternativeSlot;
            }

            var outputName = job.Spec.Parameters.GetValueOrDefault(
                    $"{GeoprocessingProtocolMetadataKeys.OutputNamePrefix}{slotIndex}")
                ?? job.Spec.Parameters.GetValueOrDefault(
                    $"{GeoprocessingProtocolMetadataKeys.GPServerOutputNamePrefix}{slotIndex}");

            var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(outputName))
            {
                metadata[GeoprocessingProtocolMetadataKeys.GeoServicesOutputParameterMetadataKey] = outputName;
            }

            AppendStepReportMetadata(metadata, job);

            // The sink's committed receipt and immutable job spec are the two halves of
            // a materialized destination identity. Neither caller-authored output kinds
            // nor an arbitrary artifact URI may by themselves authorize publication.
            AppendCommittedPostgisDestination(metadata, job, reference, index, kind);

            // Typed raster output descriptors become metadata-rich artifacts.
            // Staged objects use the protocol-neutral authenticated content route as
            // their canonical Uri, while bounded inline descriptors keep the legacy
            // data-URI shape. Adapters verify matching store availability before
            // advertising the staged route.
            string? uri = string.IsNullOrWhiteSpace(reference) ? null : reference;
            string? contentType;
            if (RasterOutputJson.TryDeserialize(reference, out var descriptor)
                && IsValidDescriptorForJob(descriptor, job))
            {
                AppendDescriptorMetadata(metadata, descriptor);
                contentType = descriptor.Content.MediaType;
                uri = descriptor is InlineRasterOutputDescriptor inline
                    ? $"data:{descriptor.Content.MediaType};base64,{Convert.ToBase64String(inline.Payload)}"
                    : null;

                if (descriptor is StagedObjectRasterOutputDescriptor)
                {
                    uri = RasterOutputContentRoutes.BuildRelative(job.OperationId, index);
                    metadata[RasterOutputArtifactMetadata.ContentRoute] = uri;
                }
            }
            else if (RasterOutputJson.LooksLikeDescriptor(reference))
            {
                // Descriptor-shaped but not interpretable by this release (for example
                // a future contract version). The raw JSON carries store-internal
                // identities (store reference, object key) that must never become the
                // client-facing href/value — surface the artifact as unavailable.
                uri = null;
                contentType = null;
                metadata[RasterOutputArtifactMetadata.Unsupported] = "true";
            }
            else
            {
                contentType = InferContentType(reference, kind);
            }

            artifacts.Add((new ArtifactRef
            {
                ArtifactId = $"{job.OperationId}:artifact:{artifacts.Count + 1}",
                Kind = kind,
                Label = string.IsNullOrWhiteSpace(outputName)
                    ? BuildArtifactLabel(kind, index)
                    : outputName,
                Uri = uri,
                ContentType = contentType,
                Metadata = metadata
            }, reference));
        }

        return [.. artifacts];
    }

    private static int ClaimMatchingOutputSlot(
        ArtifactKind[] outputKinds,
        ArtifactKind artifactKind,
        HashSet<int> claimedSlots)
    {
        for (var slot = 0; slot < outputKinds.Length; slot++)
        {
            if (outputKinds[slot] == artifactKind && claimedSlots.Add(slot))
            {
                return slot;
            }
        }

        return -1;
    }

    private static ArtifactKind InferCustomArtifactKind(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        if (ext.Equals(".parquet", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".geojson", StringComparison.OrdinalIgnoreCase))
        {
            return ArtifactKind.FeatureLayer;
        }

        if (ext.Equals(".tif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase))
        {
            return ArtifactKind.Raster;
        }

        if (fileName.Equals("provenance.json", StringComparison.OrdinalIgnoreCase))
        {
            return ArtifactKind.Report;
        }

        return ArtifactKind.File;
    }

    private static string InferCustomArtifactContentType(string fileName, string fallback)
    {
        var ext = Path.GetExtension(fileName);
        return ext.ToLowerInvariant() switch
        {
            ".parquet" => "application/vnd.apache.parquet",
            ".geojson" => "application/geo+json",
            ".tif" or ".tiff" => "image/tiff; application=geotiff; profile=cloud-optimized",
            ".json" => "application/json",
            _ => string.IsNullOrWhiteSpace(fallback) ? "application/octet-stream" : fallback,
        };
    }

    private static readonly string[] ReportParameterKeys =
    [
        "distance",
        "unit",
        "units",
        "dissolve",
        "mode",
        "groupByFields",
        "zFactor",
        "cellSize",
        "cellSizeMeters"
    ];

    private static void AppendStepReportMetadata(Dictionary<string, string> metadata, ExecutionJobRecord job)
    {
        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        foreach (var key in ReportParameterKeys)
        {
            if (metadata.ContainsKey(key))
            {
                continue;
            }

            if (job.Spec.Parameters.TryGetValue(prefix + key, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                metadata[key] = value;
            }
        }
    }

    private static void AppendCommittedPostgisDestination(
        Dictionary<string, string> metadata,
        ExecutionJobRecord job,
        string reference,
        int index,
        ArtifactKind kind)
    {
        const string processId = Execution.ExternalPostgisSinkExecutor.HandledProcessId;
        if (job.Status != ExecutionJobStatus.Succeeded ||
            job.Spec.Kind != ExecutionJobKind.Geoprocessing ||
            kind != ArtifactKind.FeatureLayer ||
            index != 0 ||
            job.ArtifactReferences.Count != 1 ||
            job.CommittedEffectReferences.Count != 1 ||
            !string.Equals(job.CommittedEffectReferences[0], reference, StringComparison.Ordinal) ||
            !job.Spec.Parameters.TryGetValue(ExecutionJobParameterKeys.GeoprocessingProcessDefinitions, out var processes) ||
            !string.Equals(processes, processId, StringComparison.Ordinal))
        {
            return;
        }

        var inputs = new Execution.StepInputReader(job.Spec.Parameters);
        if (!inputs.TryGet("connectionId", out var rawConnectionId) ||
            inputs.TryGet("connectionName", out _) ||
            !Guid.TryParse(rawConnectionId, out var connectionId) ||
            connectionId == Guid.Empty ||
            !inputs.TryGet("table", out var table) ||
            !ValidPostgisIdentifier(table))
        {
            return;
        }

        var schema = inputs.GetOrDefault("schema", "public");
        if (!ValidPostgisIdentifier(schema) ||
            ImportTargetSchemaPolicy.IsReserved(schema, [ImportTargetSchemaPolicy.DefaultMetadataSchema]) ||
            !TryReadCommittedSinkReceipt(reference, processId, schema, table!, out var endpointFingerprint))
        {
            return;
        }

        metadata["connectionId"] = connectionId.ToString("D");
        metadata["schema"] = schema;
        metadata["table"] = table!;
        metadata[ConnectionEndpointFingerprint.MetadataKey] = endpointFingerprint;
    }

    private static bool TryReadCommittedSinkReceipt(
        string reference,
        string processId,
        string schema,
        string table,
        out string endpointFingerprint)
    {
        endpointFingerprint = string.Empty;
        const string prefix = Execution.SinkResultArtifact.DataUriPrefix;
        // This sink emits a tiny fixed-shape descriptor. Bound decoding even if a
        // corrupt durable record supplies a much larger reference.
        if (!reference.StartsWith(prefix, StringComparison.Ordinal) || reference.Length > 4096)
        {
            return false;
        }

        try
        {
            var bytes = Convert.FromBase64String(reference[prefix.Length..]);
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            // Duplicate names can make different JSON consumers choose different
            // values. Reject them before comparing the receipt with the job spec.
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    return false;
                }
            }

            if (!root.TryGetProperty("processId", out var actualProcess) ||
                actualProcess.ValueKind != JsonValueKind.String ||
                !string.Equals(actualProcess.GetString(), processId, StringComparison.Ordinal) ||
                !root.TryGetProperty("schema", out var actualSchema) ||
                actualSchema.ValueKind != JsonValueKind.String ||
                !string.Equals(actualSchema.GetString(), schema, StringComparison.Ordinal) ||
                !root.TryGetProperty("table", out var actualTable) ||
                actualTable.ValueKind != JsonValueKind.String ||
                !string.Equals(actualTable.GetString(), table, StringComparison.Ordinal) ||
                !root.TryGetProperty("committed", out var committed) ||
                committed.ValueKind != JsonValueKind.True ||
                root.TryGetProperty("partial", out _) ||
                !root.TryGetProperty("endpointFingerprint", out var fingerprint) ||
                fingerprint.ValueKind != JsonValueKind.String ||
                !ConnectionEndpointFingerprint.IsWellFormed(fingerprint.GetString()))
            {
                return false;
            }

            endpointFingerprint = fingerprint.GetString()!;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool ValidPostgisIdentifier(string? value)
    {
        if (string.IsNullOrEmpty(value) ||
            !(char.IsAsciiLetter(value[0]) || value[0] == '_'))
        {
            return false;
        }

        return value.Skip(1).All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }

    private static bool IsValidDescriptorForJob(
        RasterOutputDescriptor descriptor,
        ExecutionJobRecord job)
        => RasterOutputDescriptorValidator.Validate(descriptor).IsValid
           && string.Equals(descriptor.JobId, job.OperationId, StringComparison.Ordinal)
           && descriptor.AttemptNumber == job.AttemptCount;

    private static void AppendDescriptorMetadata(
        Dictionary<string, string> metadata,
        RasterOutputDescriptor descriptor)
    {
        metadata[RasterOutputArtifactMetadata.Attempt] =
            descriptor.AttemptNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
        metadata[RasterOutputArtifactMetadata.OutputName] = descriptor.OutputName;
        metadata[RasterOutputArtifactMetadata.SizeBytes] =
            descriptor.Content.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        metadata[RasterOutputArtifactMetadata.MediaType] = descriptor.Content.MediaType;
        metadata[RasterOutputArtifactMetadata.ProducingEngine] = descriptor.ProducingEngine;
        if (descriptor.Content.Checksum is { } checksum)
        {
            metadata[RasterOutputArtifactMetadata.Checksum] = $"{checksum.Algorithm}:{checksum.Value}";
        }

        if (descriptor.Grid is { } grid)
        {
            metadata[RasterOutputArtifactMetadata.GridWidth] =
                grid.Width.ToString(System.Globalization.CultureInfo.InvariantCulture);
            metadata[RasterOutputArtifactMetadata.GridHeight] =
                grid.Height.ToString(System.Globalization.CultureInfo.InvariantCulture);
            metadata[RasterOutputArtifactMetadata.GridBandCount] =
                grid.BandCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            metadata[RasterOutputArtifactMetadata.GridBitsPerSample] =
                grid.BitsPerSample.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (grid.PixelScale is { } pixelScale)
            {
                metadata[RasterOutputArtifactMetadata.GridPixelScaleX] =
                    pixelScale.X.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                metadata[RasterOutputArtifactMetadata.GridPixelScaleY] =
                    pixelScale.Y.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
            }
            if (!string.IsNullOrWhiteSpace(grid.CoordinateReferenceSystem))
            {
                metadata[RasterOutputArtifactMetadata.GridCrs] = grid.CoordinateReferenceSystem;
            }
        }

        if (descriptor.Lineage is { } lineage)
        {
            if (!string.IsNullOrWhiteSpace(lineage.ProcessId))
            {
                metadata[RasterOutputArtifactMetadata.LineageProcessId] = lineage.ProcessId;
            }

            if (!string.IsNullOrWhiteSpace(lineage.PlanId))
            {
                metadata[RasterOutputArtifactMetadata.LineagePlanId] = lineage.PlanId;
            }

            if (lineage.SourceReferences.Count > 0)
            {
                metadata[RasterOutputArtifactMetadata.LineageSources] =
                    string.Join('|', lineage.SourceReferences);
            }
        }

        if (descriptor is StagedObjectRasterOutputDescriptor staged)
        {
            metadata[RasterOutputArtifactMetadata.Staged] = "true";
            metadata[RasterOutputArtifactMetadata.StoreProvider] = staged.Provider.ToString();
            metadata[RasterOutputArtifactMetadata.StoreReference] = staged.StoreReference;
            metadata[RasterOutputArtifactMetadata.ObjectKey] = staged.ObjectKey;
        }
        else if (descriptor is PostgisRasterOutputDescriptor postgis)
        {
            metadata[RasterOutputArtifactMetadata.RegisteredLayerId] =
                postgis.LayerId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static ProvenanceRecord BuildProvenance(
        ExecutionJobRecord job,
        IProcessCatalog processCatalog,
        ArtifactRef[] artifacts)
    {
        // Authoritative release identity is ALWAYS server-stamped from the admitted
        // job record's pinned release lock — never trusted from worker-written JSON.
        var releaseLockDigest = job.Spec.Parameters.GetValueOrDefault(GpProcessReleaseAdmission.ReleaseLockDigestParam);
        var workerImage = job.Spec.Parameters.GetValueOrDefault(GpProcessReleaseAdmission.WorkerImageParam);
        string? runtimeImageDigest = null;
        if (!string.IsNullOrWhiteSpace(workerImage))
        {
            var atIdx = workerImage.IndexOf("@sha256:", StringComparison.Ordinal);
            if (atIdx >= 0)
            {
                runtimeImageDigest = workerImage[(atIdx + 1)..];
            }
        }

        var weightsSha256 = job.Spec.Parameters.GetValueOrDefault(CustomCodeJobContract.WeightsSha256Param);
        var sources = new List<ProvenanceSource>();
        if (!string.IsNullOrWhiteSpace(releaseLockDigest))
        {
            sources.Add(new ProvenanceSource
            {
                SourceId = job.Spec.Parameters.GetValueOrDefault(GpProcessReleaseAdmission.ReleaseProcessParam) ?? "release-pack",
                Version = releaseLockDigest,
                Description = "Server-verified process release lock",
            });
        }

        var computeDevice = job.Spec.Parameters.GetValueOrDefault("honua.provenance.compute_device");
        if (string.IsNullOrWhiteSpace(computeDevice))
        {
            var hasGpu = string.Equals(job.Spec.RuntimeProfile, RuntimeProfiles.GpuPack, StringComparison.Ordinal)
                || (job.Spec.Parameters.TryGetValue(GpResourceProfile.BatchGpuCountKey, out var rawGpu)
                    && int.TryParse(rawGpu, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedGpu)
                    && parsedGpu > 0);
            computeDevice = hasGpu ? "gpu-cuda" : RuntimeProfiles.Normalize(job.Spec.RuntimeProfile);
        }

        return new ProvenanceRecord
        {
            Sources = sources,
            ProcessDefinitions = ResolveProcessDefinitions(job, processCatalog),
            ExecutedAt = job.CompletedAt,
            GeneratedArtifactIds = artifacts.Select(artifact => artifact.ArtifactId).ToArray(),
            ReleaseLockDigest = releaseLockDigest,
            RuntimeImageDigest = runtimeImageDigest,
            WeightsSha256 = weightsSha256,
            ComputeDevice = computeDevice,
        };
    }

    private static string[] ResolveProcessDefinitions(
        ExecutionJobRecord job,
        IProcessCatalog processCatalog)
    {
        if (job.Spec.Parameters.TryGetValue(
                ExecutionJobParameterKeys.GeoprocessingProcessDefinitions,
                out var serializedProcessIds))
        {
            return SplitMetadataList(serializedProcessIds);
        }

        if (job.Spec.Parameters.TryGetValue(
                GeoprocessingProtocolMetadataKeys.GPServerTaskName,
                out var gpTaskName) &&
            !string.IsNullOrWhiteSpace(gpTaskName) &&
            processCatalog.GetProcess(gpTaskName) != null)
        {
            return [gpTaskName];
        }

        return [];
    }

    private static ArtifactKind[] ResolveOutputArtifactKinds(
        ExecutionJobRecord job,
        IProcessCatalog processCatalog)
    {
        if (job.Spec.Parameters.TryGetValue(
                ExecutionJobParameterKeys.GeoprocessingOutputArtifactKinds,
                out var serializedKinds))
        {
            var parsedKinds = SplitMetadataList(serializedKinds)
                .Select(DefinedEnumParser.ParseOrNull<ArtifactKind>)
                .Where(kind => kind.HasValue)
                .Select(kind => kind!.Value)
                .ToArray();

            if (parsedKinds.Length > 0)
            {
                return parsedKinds;
            }
        }

        var processDefinitions = ResolveProcessDefinitions(job, processCatalog);
        if (processDefinitions.Length == 1)
        {
            var definition = processCatalog.GetProcess(processDefinitions[0]);
            if (definition != null)
            {
                return [.. definition.OutputArtifactKinds];
            }
        }

        return [];
    }

    private static string ResolvePlanLabel(ExecutionJobRecord job)
        => job.Spec.Parameters.GetValueOrDefault(ExecutionJobParameterKeys.GeoprocessingPlanId)
            ?? job.OperationId;

    private static string BuildArtifactLabel(ArtifactKind kind, int index)
        => kind switch
        {
            ArtifactKind.FeatureLayer => $"featureLayer{index + 1}",
            ArtifactKind.Table => $"table{index + 1}",
            ArtifactKind.Raster => $"raster{index + 1}",
            ArtifactKind.File => $"file{index + 1}",
            ArtifactKind.Report => $"report{index + 1}",
            ArtifactKind.Map => $"map{index + 1}",
            ArtifactKind.Scalar => $"scalar{index + 1}",
            ArtifactKind.AppBundle => $"bundle{index + 1}",
            _ => $"artifact{index + 1}"
        };

    private static string? InferContentType(string? reference, ArtifactKind kind)
    {
        if (!string.IsNullOrWhiteSpace(reference))
        {
            // A committed sink's data URI contains a JSON receipt describing the
            // materialized layer, not inline GeoJSON geometry. Its media type must
            // describe the bytes even when the artifact kind is FeatureLayer.
            if (reference.StartsWith(Execution.SinkResultArtifact.DataUriPrefix, StringComparison.Ordinal))
            {
                return "application/json";
            }

            if (reference.EndsWith(".geojson", StringComparison.OrdinalIgnoreCase) ||
                reference.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && kind == ArtifactKind.FeatureLayer)
            {
                return "application/geo+json";
            }

            if (reference.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                return "application/json";
            }

            if (reference.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            {
                return "text/csv";
            }

            if (reference.EndsWith(".tif", StringComparison.OrdinalIgnoreCase) ||
                reference.EndsWith(".tiff", StringComparison.OrdinalIgnoreCase))
            {
                return "image/tiff";
            }
        }

        return kind switch
        {
            ArtifactKind.FeatureLayer => "application/geo+json",
            ArtifactKind.Table or ArtifactKind.Report or ArtifactKind.Scalar => "application/json",
            _ => null
        };
    }

    private static string[] SplitMetadataList(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split(
                ExecutionJobParameterKeys.MetadataListSeparator,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
