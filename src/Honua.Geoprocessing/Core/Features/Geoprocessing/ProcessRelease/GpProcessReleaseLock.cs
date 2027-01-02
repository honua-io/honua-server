// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Honua.Geoprocessing.Release;

// The digest is the SHA-256 of canonical JSON with keys sorted at every level and no whitespace, matching the Python lock tool, so file formatting does not change the identity.
public sealed record GpProcessReleaseLock
{
    public const string SchemaId = "honua.gp-process-release-lock/v1";

    public const string SchemaIdV2 = "honua.gp-process-release-lock/v2";

    public required GpReleaseProcess Process { get; init; }

    public required GpReleaseSource Source { get; init; }

    public required GpReleaseFileDigest DependencyLock { get; init; }

    public required GpReleaseRuntimeImage RuntimeImage { get; init; }

    public required string WorkflowVersion { get; init; }

    public required IReadOnlyList<GpReleaseConfigurationReference> ConfigurationReferences { get; init; }

    public required IReadOnlyList<GpReleaseTarget> Targets { get; init; }

    public required GpReleaseCompatibility Compatibility { get; init; }

    public required IReadOnlyList<GpReleaseArtifact> Artifacts { get; init; }

    public required IReadOnlyList<GpReleaseValidationReceipt> ValidationReceipts { get; init; }

    public required string GeneratedAt { get; init; }

    public GpReleaseManagedPack? ManagedPack { get; init; }

    public string Digest => Sha256Of(ToCanonicalJsonBytes());

    public string ShortDigest => Digest.Substring("sha256:".Length, 12);

    public string ToCanonicalJson() => Encoding.UTF8.GetString(ToCanonicalJsonBytes());

    public byte[] ToCanonicalJsonBytes() => Serialize(indented: false);

    public string ToIndentedJson() => Encoding.UTF8.GetString(Serialize(indented: true)) + "\n";

    public static GpProcessReleaseLock Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new GpProcessReleaseLockException(["lock is not valid JSON: " + ex.Message]);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new GpProcessReleaseLockException(["lock must be a JSON object"]);
            }

            var errors = new List<string>();
            var result = new LockReader(errors).Read(root);
            if (errors.Count > 0 || result is null)
            {
                throw new GpProcessReleaseLockException(errors);
            }

            var validation = result.Validate();
            if (validation.Count > 0)
            {
                throw new GpProcessReleaseLockException(validation);
            }

            return result;
        }
    }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        void Check(bool ok, string message)
        {
            if (!ok)
            {
                errors.Add(message);
            }
        }

        Check(LockPatterns.ProcessName.IsMatch(Process.Name), "process.name must match ^[a-z][a-z0-9-]{1,62}$");
        Check(LockPatterns.SemVer.IsMatch(Process.Version), "process.version must be a semantic version");
        Check(Process.Runtime is "python" or "dotnet", "process.runtime must be python or dotnet");
        Check(Process.Entrypoint.Length > 0, "process.entrypoint must not be empty");
        Check(LockPatterns.Sha256.IsMatch(Process.Contract.InputSchemaSha256), "process.contract.inputSchemaSha256 must be sha256:<64 hex>");
        Check(LockPatterns.Sha256.IsMatch(Process.Contract.OutputSchemaSha256), "process.contract.outputSchemaSha256 must be sha256:<64 hex>");
        Check(LockPatterns.Repository.IsMatch(Source.Repository), "source.repository must be owner/name");
        Check(LockPatterns.GitSha.IsMatch(Source.Sha), "source.sha must be a full 40-hex commit SHA");
        Check(LockPatterns.DescriptorPath.IsMatch(Source.DescriptorPath), "source.descriptorPath must be a .yaml or .yml path without spaces");
        Check(DependencyLock.Path.Length > 0, "dependencyLock.path must not be empty");
        Check(LockPatterns.Sha256.IsMatch(DependencyLock.Sha256), "dependencyLock.sha256 must be sha256:<64 hex>");
        Check(LockPatterns.ImageReference.IsMatch(RuntimeImage.Reference), "runtimeImage.reference must be registry/repository@sha256:<64 hex>");
        Check(LockPatterns.Sha256.IsMatch(RuntimeImage.Digest), "runtimeImage.digest must be sha256:<64 hex>");
        Check(RuntimeImage.Reference.EndsWith("@" + RuntimeImage.Digest, StringComparison.Ordinal), "runtimeImage.reference must end with runtimeImage.digest");
        Check(LockPatterns.WorkflowVersion.IsMatch(WorkflowVersion), "workflowVersion must match ^[A-Za-z0-9._-]{1,64}$");
        foreach (var reference in ConfigurationReferences)
        {
            Check(LockPatterns.ConfigurationName.IsMatch(reference.Name), $"configurationReferences[{reference.Name}].name must match ^[A-Z][A-Z0-9_]{{0,63}}$");
            Check(LockPatterns.ConfigurationReference.IsMatch(reference.Reference), $"configurationReferences[{reference.Name}].reference must be an aws:secretsmanager:, azure:keyvault: or ref: reference, never a value");
        }

        Check(Targets.Count > 0, "targets must name at least one execution target");
        foreach (var target in Targets)
        {
            Check(target.Kind is "kubernetes-job" or "aws-batch", $"targets[{target.Kind}].kind must be kubernetes-job or aws-batch");
            Check(LockPatterns.Sha256.IsMatch(target.WorkerImageDigest), $"targets[{target.Kind}].workerImageDigest must be sha256:<64 hex>");
            Check(target.ChartVersion is null || LockPatterns.SemVer.IsMatch(target.ChartVersion), $"targets[{target.Kind}].chartVersion must be a semantic version");
            Check(target.JobDefinitionName is null || LockPatterns.JobDefinitionName.IsMatch(target.JobDefinitionName), $"targets[{target.Kind}].jobDefinitionName must match ^[A-Za-z0-9_-]{{1,128}}$");
        }

        Check(Compatibility.ServerContractVersion.Minimum >= 1, "compatibility.serverContractVersion.minimum must be at least 1");
        Check(Compatibility.ServerContractVersion.Maximum >= Compatibility.ServerContractVersion.Minimum, "compatibility.serverContractVersion.maximum must not be below minimum");
        Check(Artifacts.Count > 0, "artifacts must name at least one artifact");
        foreach (var artifact in Artifacts)
        {
            Check(LockPatterns.ArtifactName.IsMatch(artifact.Name), $"artifacts[{artifact.Name}].name must match ^[A-Za-z0-9][A-Za-z0-9._-]{{0,127}}$");
            Check(LockPatterns.Sha256.IsMatch(artifact.Sha256), $"artifacts[{artifact.Name}].sha256 must be sha256:<64 hex>");
            Check(artifact.SizeBytes >= 1, $"artifacts[{artifact.Name}].sizeBytes must be at least 1");
        }

        Check(ValidationReceipts.Count > 0, "validation.receipts must hold at least one passed receipt");
        foreach (var receipt in ValidationReceipts)
        {
            Check(receipt.Name.Length > 0, "validation.receipts[].name must not be empty");
            Check(LockPatterns.Sha256.IsMatch(receipt.Sha256), $"validation.receipts[{receipt.Name}].sha256 must be sha256:<64 hex>");
            Check(receipt.Status == "pass", $"validation.receipts[{receipt.Name}].status must be pass");
        }

        Check(LockPatterns.TryParseGeneratedAt(GeneratedAt, out _), "generatedAt must be yyyy-MM-ddTHH:mm:ssZ");
        if (ManagedPack is { } mp)
        {
            Check(mp.ExecutionMode is GpReleaseManagedPack.GitCustomCodeMode or GpReleaseManagedPack.BakedPackMode,
                "managedPack.executionMode must be git-customcode or baked-pack");
            Check(mp.RuntimeProfile is "custom-code" or "gpu-nvidia",
                "managedPack.runtimeProfile must be custom-code or gpu-nvidia");
            Check(mp.GpuResources.GpuCount is >= 1 and <= 8, "managedPack.gpuResources.gpuCount must be between 1 and 8");
            Check(mp.GpuResources.Vcpus is >= 1 and <= 128, "managedPack.gpuResources.vcpus must be between 1 and 128");
            Check(mp.GpuResources.MemoryMib is >= 1024 and <= 524288, "managedPack.gpuResources.memoryMib must be between 1024 and 524288");
            Check(mp.GpuResources.ShmMib is >= 64 and <= 16384, "managedPack.gpuResources.shmMib must be between 64 and 16384");
            Check(mp.GpuResources.MaxTimeoutSeconds is >= 60 and <= 7200, "managedPack.gpuResources.maxTimeoutSeconds must be between 60 and 7200");
            Check(mp.GpuResources.MaxRetryAttempts is >= 1 and <= 3, "managedPack.gpuResources.maxRetryAttempts must be between 1 and 3");
            Check(mp.AdmissionLimits.MaxAoiAreaKm2 > 0, "managedPack.admissionLimits.maxAoiAreaKm2 must be positive");
            Check(mp.AdmissionLimits.MaxEstimatedTiles > 0, "managedPack.admissionLimits.maxEstimatedTiles must be positive");
            Check(mp.AdmissionLimits.TileSizePx > 0, "managedPack.admissionLimits.tileSizePx must be positive");
            Check(mp.AdmissionLimits.PixelResolutionM > 0, "managedPack.admissionLimits.pixelResolutionM must be positive");
            Check(mp.AdmissionLimits.EstimatedSecondsPerTile >= 0, "managedPack.admissionLimits.estimatedSecondsPerTile must be non-negative");
            Check(mp.AdmissionLimits.FixedStartupOverheadSeconds >= 0, "managedPack.admissionLimits.fixedStartupOverheadSeconds must be non-negative");
            Check(mp.AdmissionLimits.RequiredStacItemCount is >= 0 and <= 10, "managedPack.admissionLimits.requiredStacItemCount must be between 0 and 10");
            if (mp.Weights is { } w)
            {
                Check(w.Strategy is "broker-fetch" or "baked-in-image", "managedPack.weights.strategy must be broker-fetch or baked-in-image");
                Check(LockPatterns.ArtifactName.IsMatch(w.ArtifactId), "managedPack.weights.artifactId must be a safe file name");
                Check(LockPatterns.Sha256.IsMatch(w.Sha256), "managedPack.weights.sha256 must be sha256:<64 hex>");
                if (string.Equals(w.Strategy, "broker-fetch", StringComparison.Ordinal))
                {
                    var keyOk = !string.IsNullOrWhiteSpace(w.ObjectKey)
                        && w.ObjectKey.StartsWith("models/", StringComparison.Ordinal)
                        && w.ObjectKey.Length > "models/".Length
                        && !w.ObjectKey.Contains("..", StringComparison.Ordinal)
                        && !w.ObjectKey.Contains('\\', StringComparison.Ordinal)
                        && !w.ObjectKey.Contains("//", StringComparison.Ordinal);
                    Check(keyOk, "managedPack.weights.objectKey is required for broker-fetch and must stay under models/ without traversal");
                }
            }
        }
        return errors;
    }

    public static string FormatGeneratedAt(DateTimeOffset instant)
        => instant.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static string Sha256Of(ReadOnlySpan<byte> bytes) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

    private byte[] Serialize(bool indented)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = indented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
        {
            // Keys are written in ordinal order at every level: that IS the canonical form.
            writer.WriteStartObject();
            writer.WritePropertyName("artifacts");
            writer.WriteStartArray();
            foreach (var artifact in Artifacts)
            {
                writer.WriteStartObject();
                writer.WriteString("name", artifact.Name);
                writer.WriteString("sha256", artifact.Sha256);
                writer.WriteNumber("sizeBytes", artifact.SizeBytes);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WritePropertyName("compatibility");
            writer.WriteStartObject();
            writer.WritePropertyName("serverContractVersion");
            writer.WriteStartObject();
            writer.WriteNumber("maximum", Compatibility.ServerContractVersion.Maximum);
            writer.WriteNumber("minimum", Compatibility.ServerContractVersion.Minimum);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WritePropertyName("configurationReferences");
            writer.WriteStartArray();
            foreach (var reference in ConfigurationReferences)
            {
                writer.WriteStartObject();
                writer.WriteString("name", reference.Name);
                writer.WriteString("reference", reference.Reference);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WritePropertyName("dependencyLock");
            writer.WriteStartObject();
            writer.WriteString("path", DependencyLock.Path);
            writer.WriteString("sha256", DependencyLock.Sha256);
            writer.WriteEndObject();
            writer.WriteString("generatedAt", GeneratedAt);
            if (ManagedPack is { } mp)
            {
                writer.WritePropertyName("managedPack");
                writer.WriteStartObject();
                writer.WritePropertyName("admissionLimits");
                writer.WriteStartObject();
                WriteCanonicalFloat(writer, "estimatedSecondsPerTile", mp.AdmissionLimits.EstimatedSecondsPerTile);
                WriteCanonicalFloat(writer, "fixedStartupOverheadSeconds", mp.AdmissionLimits.FixedStartupOverheadSeconds);
                WriteCanonicalFloat(writer, "maxAoiAreaKm2", mp.AdmissionLimits.MaxAoiAreaKm2);
                writer.WriteNumber("maxEstimatedTiles", mp.AdmissionLimits.MaxEstimatedTiles);
                WriteCanonicalFloat(writer, "pixelResolutionM", mp.AdmissionLimits.PixelResolutionM);
                writer.WriteNumber("requiredStacItemCount", mp.AdmissionLimits.RequiredStacItemCount);
                writer.WriteNumber("tileSizePx", mp.AdmissionLimits.TileSizePx);
                writer.WriteEndObject();
                writer.WriteString("executionMode", mp.ExecutionMode);
                writer.WritePropertyName("gpuResources");
                writer.WriteStartObject();
                writer.WriteNumber("gpuCount", mp.GpuResources.GpuCount);
                writer.WriteNumber("maxRetryAttempts", mp.GpuResources.MaxRetryAttempts);
                writer.WriteNumber("maxTimeoutSeconds", mp.GpuResources.MaxTimeoutSeconds);
                writer.WriteNumber("memoryMib", mp.GpuResources.MemoryMib);
                writer.WriteNumber("shmMib", mp.GpuResources.ShmMib);
                writer.WriteNumber("vcpus", mp.GpuResources.Vcpus);
                writer.WriteEndObject();
                writer.WritePropertyName("protocolMetadata");
                writer.WriteStartObject();
                if (mp.ProtocolMetadata.Category is not null) writer.WriteString("category", mp.ProtocolMetadata.Category);
                if (mp.ProtocolMetadata.Description is not null) writer.WriteString("description", mp.ProtocolMetadata.Description);
                if (mp.ProtocolMetadata.GpServerTaskName is not null) writer.WriteString("gpServerTaskName", mp.ProtocolMetadata.GpServerTaskName);
                if (mp.ProtocolMetadata.OgcProcessId is not null) writer.WriteString("ogcProcessId", mp.ProtocolMetadata.OgcProcessId);
                if (mp.ProtocolMetadata.OutputArtifactKinds is { Count: > 0 } outKinds)
                {
                    writer.WritePropertyName("outputArtifactKinds");
                    writer.WriteStartArray();
                    foreach (var kind in outKinds) writer.WriteStringValue(kind);
                    writer.WriteEndArray();
                }
                if (mp.ProtocolMetadata.Parameters is { Count: > 0 } paramSpecs)
                {
                    writer.WritePropertyName("parameters");
                    writer.WriteStartArray();
                    foreach (var param in paramSpecs)
                    {
                        writer.WriteStartObject();
                        if (param.DefaultValue is not null) writer.WriteString("defaultValue", param.DefaultValue);
                        if (param.Description is not null) writer.WriteString("description", param.Description);
                        if (param.DisplayName is not null) writer.WriteString("displayName", param.DisplayName);
                        writer.WriteString("name", param.Name);
                        writer.WriteBoolean("required", param.Required);
                        writer.WriteString("valueType", param.ValueType);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                if (mp.ProtocolMetadata.SkillName is not null) writer.WriteString("skillName", mp.ProtocolMetadata.SkillName);
                if (mp.ProtocolMetadata.Title is not null) writer.WriteString("title", mp.ProtocolMetadata.Title);
                writer.WriteEndObject();
                writer.WriteString("runtimeProfile", mp.RuntimeProfile);
                if (mp.Weights is { } w)
                {
                    writer.WritePropertyName("weights");
                    writer.WriteStartObject();
                    writer.WriteString("artifactId", w.ArtifactId);
                    writer.WriteString("modelId", w.ModelId);
                    if (w.ObjectKey is not null) writer.WriteString("objectKey", w.ObjectKey);
                    writer.WriteString("sha256", w.Sha256);
                    writer.WriteString("strategy", w.Strategy);
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            writer.WritePropertyName("process");
            writer.WriteStartObject();
            writer.WritePropertyName("contract");
            writer.WriteStartObject();
            writer.WriteString("inputSchemaSha256", Process.Contract.InputSchemaSha256);
            writer.WriteString("outputSchemaSha256", Process.Contract.OutputSchemaSha256);
            writer.WriteEndObject();
            writer.WriteString("entrypoint", Process.Entrypoint);
            writer.WriteString("name", Process.Name);
            writer.WriteString("runtime", Process.Runtime);
            writer.WriteString("version", Process.Version);
            writer.WriteEndObject();
            writer.WritePropertyName("runtimeImage");
            writer.WriteStartObject();
            writer.WriteString("digest", RuntimeImage.Digest);
            writer.WriteString("reference", RuntimeImage.Reference);
            writer.WriteEndObject();
            writer.WriteString("schema", ManagedPack is not null ? SchemaIdV2 : SchemaId);
            writer.WritePropertyName("source");
            writer.WriteStartObject();
            writer.WriteString("descriptorPath", Source.DescriptorPath);
            writer.WriteString("repository", Source.Repository);
            writer.WriteString("sha", Source.Sha);
            writer.WriteEndObject();
            writer.WritePropertyName("targets");
            writer.WriteStartArray();
            foreach (var target in Targets)
            {
                writer.WriteStartObject();
                if (target.ChartVersion is not null)
                {
                    writer.WriteString("chartVersion", target.ChartVersion);
                }

                if (target.JobDefinitionName is not null)
                {
                    writer.WriteString("jobDefinitionName", target.JobDefinitionName);
                }

                writer.WriteString("kind", target.Kind);
                writer.WriteString("workerImageDigest", target.WorkerImageDigest);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WritePropertyName("validation");
            writer.WriteStartObject();
            writer.WritePropertyName("receipts");
            writer.WriteStartArray();
            foreach (var receipt in ValidationReceipts)
            {
                writer.WriteStartObject();
                writer.WriteString("name", receipt.Name);
                writer.WriteString("sha256", receipt.Sha256);
                writer.WriteString("status", receipt.Status);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteString("workflowVersion", WorkflowVersion);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    private static void WriteCanonicalFloat(Utf8JsonWriter writer, string name, double value)
    {
        if (!double.IsFinite(value))
        {
            throw new GpProcessReleaseLockException([$"managedPack.admissionLimits.{name} must be a finite number"]);
        }

        // Match Python's json.dumps(float(x)): normalize -0.0, lowercase exponent, keep ".0" on whole values.
        var normalized = value == 0.0 ? 0.0 : value;
        var formatted = normalized.ToString("R", CultureInfo.InvariantCulture)
            .Replace("E", "e", StringComparison.Ordinal);
        if (!formatted.Contains('.', StringComparison.Ordinal)
            && !formatted.Contains('e', StringComparison.Ordinal))
        {
            formatted += ".0";
        }

        writer.WritePropertyName(name);
        writer.WriteRawValue(formatted, skipInputValidation: true);
    }

    private sealed class LockReader(List<string> errors)
    {
        private static readonly string[] RootKeys =
        [
            "schema", "process", "source", "dependencyLock", "runtimeImage", "workflowVersion",
            "configurationReferences", "targets", "compatibility", "artifacts", "validation", "generatedAt",
            "managedPack",
        ];

        public GpProcessReleaseLock? Read(JsonElement root)
        {
            RejectUnknown(root, "", RootKeys);
            var schema = String(root, "", "schema");
            if (schema is not null && schema != SchemaId && schema != SchemaIdV2)
            {
                errors.Add($"schema must be {SchemaId} or {SchemaIdV2}");
            }

            var process = Object(root, "", "process");
            var source = Object(root, "", "source");
            var dependencyLock = Object(root, "", "dependencyLock");
            var runtimeImage = Object(root, "", "runtimeImage");
            var compatibility = Object(root, "", "compatibility");
            var validation = Object(root, "", "validation");
            var workflowVersion = String(root, "", "workflowVersion");
            var generatedAt = String(root, "", "generatedAt");
            var configuration = ArrayOf(root, "", "configurationReferences");
            var targets = ArrayOf(root, "", "targets");
            var artifacts = ArrayOf(root, "", "artifacts");

            JsonElement? contract = null;
            if (process is { } p)
            {
                RejectUnknown(p, "process", ["name", "version", "runtime", "entrypoint", "contract"]);
                contract = Object(p, "process", "contract");
                if (contract is { } c)
                {
                    RejectUnknown(c, "process.contract", ["inputSchemaSha256", "outputSchemaSha256"]);
                }
            }

            if (source is { } s)
            {
                RejectUnknown(s, "source", ["repository", "sha", "descriptorPath"]);
            }

            if (dependencyLock is { } d)
            {
                RejectUnknown(d, "dependencyLock", ["path", "sha256"]);
            }

            if (runtimeImage is { } r)
            {
                RejectUnknown(r, "runtimeImage", ["reference", "digest"]);
            }

            JsonElement? serverContract = null;
            if (compatibility is { } comp)
            {
                RejectUnknown(comp, "compatibility", ["serverContractVersion"]);
                serverContract = Object(comp, "compatibility", "serverContractVersion");
                if (serverContract is { } sc)
                {
                    RejectUnknown(sc, "compatibility.serverContractVersion", ["minimum", "maximum"]);
                }
            }

            JsonElement? receipts = null;
            if (validation is { } v)
            {
                RejectUnknown(v, "validation", ["receipts"]);
                receipts = ArrayOf(v, "validation", "receipts");
            }

            if (errors.Count > 0 || process is null || source is null || dependencyLock is null
                || runtimeImage is null || contract is null || serverContract is null)
            {
                return null;
            }

            var configurationList = ReadConfigurationReferences(configuration!.Value);
            var targetList = ReadTargets(targets!.Value);
            var artifactList = ReadArtifacts(artifacts!.Value);
            var receiptList = ReadValidationReceipts(receipts!.Value);

            GpReleaseManagedPack? managedPack = null;
            if (root.TryGetProperty("managedPack", out var mpElem) && mpElem.ValueKind != JsonValueKind.Null)
            {
                if (string.Equals(schema, SchemaId, StringComparison.Ordinal))
                {
                    errors.Add($"managedPack is only permitted in {SchemaIdV2} locks (got {SchemaId})");
                }
                else
                {
                    managedPack = ReadManagedPack(mpElem);
                }
            }
            else if (string.Equals(schema, SchemaIdV2, StringComparison.Ordinal))
            {
                errors.Add($"managedPack is required in {SchemaIdV2} locks");
            }

            if (errors.Count > 0)
            {
                return null;
            }

            return new GpProcessReleaseLock
            {
                ManagedPack = managedPack,
                Process = new GpReleaseProcess
                {
                    Name = String(process!.Value, "process", "name") ?? string.Empty,
                    Version = String(process.Value, "process", "version") ?? string.Empty,
                    Runtime = String(process.Value, "process", "runtime") ?? string.Empty,
                    Entrypoint = String(process.Value, "process", "entrypoint") ?? string.Empty,
                    Contract = new GpReleaseContract
                    {
                        InputSchemaSha256 = String(contract!.Value, "process.contract", "inputSchemaSha256") ?? string.Empty,
                        OutputSchemaSha256 = String(contract.Value, "process.contract", "outputSchemaSha256") ?? string.Empty,
                    },
                },
                Source = new GpReleaseSource
                {
                    Repository = String(source!.Value, "source", "repository") ?? string.Empty,
                    Sha = String(source.Value, "source", "sha") ?? string.Empty,
                    DescriptorPath = String(source.Value, "source", "descriptorPath") ?? string.Empty,
                },
                DependencyLock = new GpReleaseFileDigest
                {
                    Path = String(dependencyLock!.Value, "dependencyLock", "path") ?? string.Empty,
                    Sha256 = String(dependencyLock.Value, "dependencyLock", "sha256") ?? string.Empty,
                },
                RuntimeImage = new GpReleaseRuntimeImage
                {
                    Reference = String(runtimeImage!.Value, "runtimeImage", "reference") ?? string.Empty,
                    Digest = String(runtimeImage.Value, "runtimeImage", "digest") ?? string.Empty,
                },
                WorkflowVersion = workflowVersion ?? string.Empty,
                ConfigurationReferences = configurationList,
                Targets = targetList,
                Compatibility = new GpReleaseCompatibility
                {
                    ServerContractVersion = new GpReleaseContractWindow
                    {
                        Minimum = ContractInteger(serverContract.Value, "minimum"),
                        Maximum = ContractInteger(serverContract.Value, "maximum"),
                    },
                },
                Artifacts = artifactList,
                ValidationReceipts = receiptList,
                GeneratedAt = generatedAt ?? string.Empty,
            };
        }

        private List<GpReleaseConfigurationReference> ReadConfigurationReferences(JsonElement array)
        {
            var list = new List<GpReleaseConfigurationReference>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    errors.Add("configurationReferences[] must be an object");
                    continue;
                }

                RejectUnknown(item, "configurationReferences[]", ["name", "reference"]);
                list.Add(new GpReleaseConfigurationReference
                {
                    Name = String(item, "configurationReferences[]", "name") ?? string.Empty,
                    Reference = String(item, "configurationReferences[]", "reference") ?? string.Empty,
                });
            }

            return list;
        }

        private List<GpReleaseTarget> ReadTargets(JsonElement array)
        {
            var list = new List<GpReleaseTarget>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    errors.Add("targets[] must be an object");
                    continue;
                }

                RejectUnknown(item, "targets[]", ["kind", "workerImageDigest", "chartVersion", "jobDefinitionName"]);
                list.Add(new GpReleaseTarget
                {
                    Kind = String(item, "targets[]", "kind") ?? string.Empty,
                    WorkerImageDigest = String(item, "targets[]", "workerImageDigest") ?? string.Empty,
                    ChartVersion = OptionalString(item, "targets[]", "chartVersion"),
                    JobDefinitionName = OptionalString(item, "targets[]", "jobDefinitionName"),
                });
            }

            return list;
        }

        private List<GpReleaseArtifact> ReadArtifacts(JsonElement array)
        {
            var list = new List<GpReleaseArtifact>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    errors.Add("artifacts[] must be an object");
                    continue;
                }

                RejectUnknown(item, "artifacts[]", ["name", "sha256", "sizeBytes"]);
                list.Add(new GpReleaseArtifact
                {
                    Name = String(item, "artifacts[]", "name") ?? string.Empty,
                    Sha256 = String(item, "artifacts[]", "sha256") ?? string.Empty,
                    SizeBytes = Integer(item, "artifacts[]", "sizeBytes"),
                });
            }

            return list;
        }

        private List<GpReleaseValidationReceipt> ReadValidationReceipts(JsonElement array)
        {
            var list = new List<GpReleaseValidationReceipt>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    errors.Add("validation.receipts[] must be an object");
                    continue;
                }

                RejectUnknown(item, "validation.receipts[]", ["name", "sha256", "status"]);
                list.Add(new GpReleaseValidationReceipt
                {
                    Name = String(item, "validation.receipts[]", "name") ?? string.Empty,
                    Sha256 = String(item, "validation.receipts[]", "sha256") ?? string.Empty,
                    Status = String(item, "validation.receipts[]", "status") ?? string.Empty,
                });
            }

            return list;
        }

        private int ContractInteger(JsonElement element, string name)
        {
            var value = Integer(element, "compatibility.serverContractVersion", name);
            if (value is < int.MinValue or > int.MaxValue)
            {
                errors.Add($"compatibility.serverContractVersion.{name} must be an Int32 integer");
                return 0;
            }

            return (int)value;
        }

        private void RejectUnknown(JsonElement element, string path, string[] allowed)
        {
            foreach (var property in element.EnumerateObject().Where(property => Array.IndexOf(allowed, property.Name) < 0))
            {
                errors.Add($"{Join(path, property.Name)} is not part of the v1 lock");
            }
        }

        private GpReleaseManagedPack? ReadManagedPack(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                errors.Add("managedPack must be an object");
                return null;
            }

            RejectUnknown(element, "managedPack", ["executionMode", "runtimeProfile", "gpuResources", "admissionLimits", "weights", "protocolMetadata"]);
            var executionMode = String(element, "managedPack", "executionMode") ?? string.Empty;
            var runtimeProfile = String(element, "managedPack", "runtimeProfile") ?? string.Empty;
            var gpuResElem = Object(element, "managedPack", "gpuResources");
            var limitsElem = Object(element, "managedPack", "admissionLimits");
            var protocolElem = Object(element, "managedPack", "protocolMetadata");

            GpReleaseGpuResources gpuResources;
            if (gpuResElem is { } g)
            {
                RejectUnknown(g, "managedPack.gpuResources", ["gpuCount", "vcpus", "memoryMib", "shmMib", "maxTimeoutSeconds", "maxRetryAttempts"]);
                gpuResources = new GpReleaseGpuResources
                {
                    GpuCount = RequiredInt32(g, "managedPack.gpuResources", "gpuCount"),
                    Vcpus = RequiredInt32(g, "managedPack.gpuResources", "vcpus"),
                    MemoryMib = RequiredInt32(g, "managedPack.gpuResources", "memoryMib"),
                    ShmMib = RequiredInt32(g, "managedPack.gpuResources", "shmMib"),
                    MaxTimeoutSeconds = RequiredInt32(g, "managedPack.gpuResources", "maxTimeoutSeconds"),
                    MaxRetryAttempts = RequiredInt32(g, "managedPack.gpuResources", "maxRetryAttempts"),
                };
            }
            else
            {
                gpuResources = new GpReleaseGpuResources();
            }

            GpReleaseAdmissionLimits admissionLimits;
            if (limitsElem is { } l)
            {
                RejectUnknown(l, "managedPack.admissionLimits",
                [
                    "maxAoiAreaKm2", "maxEstimatedTiles", "tileSizePx", "pixelResolutionM",
                    "estimatedSecondsPerTile", "fixedStartupOverheadSeconds", "requiredStacItemCount",
                ]);
                admissionLimits = new GpReleaseAdmissionLimits
                {
                    MaxAoiAreaKm2 = RequiredDouble(l, "managedPack.admissionLimits", "maxAoiAreaKm2"),
                    MaxEstimatedTiles = RequiredInt32(l, "managedPack.admissionLimits", "maxEstimatedTiles"),
                    TileSizePx = RequiredInt32(l, "managedPack.admissionLimits", "tileSizePx"),
                    PixelResolutionM = RequiredDouble(l, "managedPack.admissionLimits", "pixelResolutionM"),
                    EstimatedSecondsPerTile = RequiredDouble(l, "managedPack.admissionLimits", "estimatedSecondsPerTile"),
                    FixedStartupOverheadSeconds = RequiredDouble(l, "managedPack.admissionLimits", "fixedStartupOverheadSeconds"),
                    RequiredStacItemCount = RequiredInt32(l, "managedPack.admissionLimits", "requiredStacItemCount"),
                };
            }
            else
            {
                admissionLimits = new GpReleaseAdmissionLimits();
            }

            GpReleaseWeights? weights = null;
            if (element.TryGetProperty("weights", out var wElem) && wElem.ValueKind != JsonValueKind.Null)
            {
                if (wElem.ValueKind != JsonValueKind.Object)
                {
                    errors.Add("managedPack.weights must be an object");
                }
                else
                {
                    RejectUnknown(wElem, "managedPack.weights", ["strategy", "modelId", "artifactId", "sha256", "objectKey"]);
                    weights = new GpReleaseWeights
                    {
                        Strategy = String(wElem, "managedPack.weights", "strategy") ?? string.Empty,
                        ModelId = String(wElem, "managedPack.weights", "modelId") ?? string.Empty,
                        ArtifactId = String(wElem, "managedPack.weights", "artifactId") ?? string.Empty,
                        Sha256 = String(wElem, "managedPack.weights", "sha256") ?? string.Empty,
                        ObjectKey = OptionalString(wElem, "managedPack.weights", "objectKey"),
                    };
                }
            }

            var protocolMetadata = new GpReleaseProtocolMetadata();
            if (protocolElem is { } pElem)
            {
                RejectUnknown(pElem, "managedPack.protocolMetadata",
                [
                    "ogcProcessId", "gpServerTaskName", "skillName", "title", "description",
                    "category", "parameters", "outputArtifactKinds",
                ]);
                protocolMetadata = new GpReleaseProtocolMetadata
                {
                    OgcProcessId = OptionalString(pElem, "managedPack.protocolMetadata", "ogcProcessId"),
                    GpServerTaskName = OptionalString(pElem, "managedPack.protocolMetadata", "gpServerTaskName"),
                    SkillName = OptionalString(pElem, "managedPack.protocolMetadata", "skillName"),
                    Title = OptionalString(pElem, "managedPack.protocolMetadata", "title"),
                    Description = OptionalString(pElem, "managedPack.protocolMetadata", "description"),
                    Category = OptionalString(pElem, "managedPack.protocolMetadata", "category"),
                    Parameters = ReadOptionalParameterSpecs(pElem),
                    OutputArtifactKinds = ReadOptionalStringArray(pElem, "managedPack.protocolMetadata", "outputArtifactKinds"),
                };
            }

            return new GpReleaseManagedPack
            {
                ExecutionMode = executionMode,
                RuntimeProfile = runtimeProfile,
                GpuResources = gpuResources,
                AdmissionLimits = admissionLimits,
                Weights = weights,
                ProtocolMetadata = protocolMetadata,
            };
        }

        private int RequiredInt32(JsonElement element, string path, string name)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                errors.Add($"{Join(path, name)} is required");
                return 0;
            }

            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var parsed))
            {
                errors.Add($"{Join(path, name)} must be an integer");
                return 0;
            }

            return parsed;
        }

        private double RequiredDouble(JsonElement element, string path, string name)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                errors.Add($"{Join(path, name)} is required");
                return 0.0;
            }

            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var parsed) || !double.IsFinite(parsed))
            {
                errors.Add($"{Join(path, name)} must be a finite number");
                return 0.0;
            }

            return parsed;
        }

        private List<GpReleaseParameterSpec>? ReadOptionalParameterSpecs(JsonElement element)
        {
            if (!element.TryGetProperty("parameters", out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.Array)
            {
                errors.Add("managedPack.protocolMetadata.parameters must be an array");
                return null;
            }

            var list = new List<GpReleaseParameterSpec>();
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    errors.Add("managedPack.protocolMetadata.parameters[] must be an object");
                    continue;
                }

                RejectUnknown(item, "managedPack.protocolMetadata.parameters[]",
                    ["name", "displayName", "description", "valueType", "required", "defaultValue"]);
                var required = false;
                if (item.TryGetProperty("required", out var reqProp))
                {
                    if (reqProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        errors.Add("managedPack.protocolMetadata.parameters[].required must be a boolean");
                    }
                    else
                    {
                        required = reqProp.GetBoolean();
                    }
                }

                list.Add(new GpReleaseParameterSpec
                {
                    Name = String(item, "managedPack.protocolMetadata.parameters[]", "name") ?? string.Empty,
                    DisplayName = OptionalString(item, "managedPack.protocolMetadata.parameters[]", "displayName"),
                    Description = OptionalString(item, "managedPack.protocolMetadata.parameters[]", "description"),
                    ValueType = OptionalString(item, "managedPack.protocolMetadata.parameters[]", "valueType") ?? "Text",
                    Required = required,
                    DefaultValue = OptionalString(item, "managedPack.protocolMetadata.parameters[]", "defaultValue"),
                });
            }

            return list;
        }

        private List<string>? ReadOptionalStringArray(JsonElement element, string path, string name)
        {
            if (!element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.Array)
            {
                errors.Add($"{Join(path, name)} must be an array");
                return null;
            }

            var list = new List<string>();
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    errors.Add($"{Join(path, name)}[] must be a string");
                    continue;
                }

                list.Add(item.GetString() ?? string.Empty);
            }

            return list;
        }

        private string? String(JsonElement element, string path, string name)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                errors.Add($"{Join(path, name)} is required");
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                errors.Add($"{Join(path, name)} must be a string");
                return null;
            }

            return value.GetString();
        }

        private string? OptionalString(JsonElement element, string path, string name)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                errors.Add($"{Join(path, name)} must be a string");
                return null;
            }

            return value.GetString();
        }

        private long Integer(JsonElement element, string path, string name)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                errors.Add($"{Join(path, name)} is required");
                return 0;
            }

            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number))
            {
                errors.Add($"{Join(path, name)} must be an integer");
                return 0;
            }

            return number;
        }

        private JsonElement? Object(JsonElement element, string path, string name)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                errors.Add($"{Join(path, name)} is required");
                return null;
            }

            if (value.ValueKind != JsonValueKind.Object)
            {
                errors.Add($"{Join(path, name)} must be an object");
                return null;
            }

            return value;
        }

        private JsonElement? ArrayOf(JsonElement element, string path, string name)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                errors.Add($"{Join(path, name)} is required");
                return null;
            }

            if (value.ValueKind != JsonValueKind.Array)
            {
                errors.Add($"{Join(path, name)} must be an array");
                return null;
            }

            return value;
        }

        private static string Join(string path, string name) => path.Length == 0 ? name : path + "." + name;
    }
}

public sealed record GpReleaseProcess
{
    public required string Name { get; init; }

    public required string Version { get; init; }

    public required string Runtime { get; init; }

    public required string Entrypoint { get; init; }

    public required GpReleaseContract Contract { get; init; }
}

public sealed record GpReleaseContract
{
    public required string InputSchemaSha256 { get; init; }

    public required string OutputSchemaSha256 { get; init; }
}

public sealed record GpReleaseSource
{
    public required string Repository { get; init; }

    public required string Sha { get; init; }

    public required string DescriptorPath { get; init; }
}

public sealed record GpReleaseFileDigest
{
    public required string Path { get; init; }

    public required string Sha256 { get; init; }
}

public sealed record GpReleaseRuntimeImage
{
    public required string Reference { get; init; }

    public required string Digest { get; init; }
}

public sealed record GpReleaseConfigurationReference
{
    public required string Name { get; init; }

    // A configuration entry is a secrets-manager, key-vault, or ref pointer, never the secret value.
    public required string Reference { get; init; }
}

public sealed record GpReleaseTarget
{
    public required string Kind { get; init; }

    public required string WorkerImageDigest { get; init; }

    public string? ChartVersion { get; init; }

    public string? JobDefinitionName { get; init; }
}

public sealed record GpReleaseCompatibility
{
    public required GpReleaseContractWindow ServerContractVersion { get; init; }
}

public sealed record GpReleaseContractWindow
{
    public required int Minimum { get; init; }

    public required int Maximum { get; init; }
}

public sealed record GpReleaseArtifact
{
    public required string Name { get; init; }

    public required string Sha256 { get; init; }

    public required long SizeBytes { get; init; }
}

public sealed record GpReleaseValidationReceipt
{
    public required string Name { get; init; }

    public required string Sha256 { get; init; }

    public required string Status { get; init; }
}

public sealed record GpReleaseManagedPack
{
    public const string GitCustomCodeMode = "git-customcode";

    public const string BakedPackMode = "baked-pack";

    public required string ExecutionMode { get; init; }

    public required string RuntimeProfile { get; init; }

    public required GpReleaseGpuResources GpuResources { get; init; }

    public required GpReleaseAdmissionLimits AdmissionLimits { get; init; }

    public GpReleaseWeights? Weights { get; init; }

    public GpReleaseProtocolMetadata ProtocolMetadata { get; init; } = new();
}

public sealed record GpReleaseGpuResources
{
    public int GpuCount { get; init; } = 1;

    public int Vcpus { get; init; } = 4;

    public int MemoryMib { get; init; } = 14336;

    public int ShmMib { get; init; } = 8192;

    public int MaxTimeoutSeconds { get; init; } = 1800;

    public int MaxRetryAttempts { get; init; } = 2;
}

public sealed record GpReleaseAdmissionLimits
{
    public double MaxAoiAreaKm2 { get; init; } = 500.0;

    public int MaxEstimatedTiles { get; init; } = 256;

    public int TileSizePx { get; init; } = 512;

    public double PixelResolutionM { get; init; } = 10.0;

    public double EstimatedSecondsPerTile { get; init; } = 0.35;

    public double FixedStartupOverheadSeconds { get; init; } = 180.0;

    public int RequiredStacItemCount { get; init; } = 2;
}

public sealed record GpReleaseWeights
{
    public required string Strategy { get; init; }

    public required string ModelId { get; init; }

    public required string ArtifactId { get; init; }

    public required string Sha256 { get; init; }

    public string? ObjectKey { get; init; }
}

public sealed record GpReleaseProtocolMetadata
{
    public string? OgcProcessId { get; init; }

    public string? GpServerTaskName { get; init; }

    public string? SkillName { get; init; }

    public string? Title { get; init; }

    public string? Description { get; init; }

    public string? Category { get; init; }

    public IReadOnlyList<GpReleaseParameterSpec>? Parameters { get; init; }

    public IReadOnlyList<string>? OutputArtifactKinds { get; init; }
}

public sealed record GpReleaseParameterSpec
{
    public required string Name { get; init; }

    public string? DisplayName { get; init; }

    public string? Description { get; init; }

    public string ValueType { get; init; } = "Text";

    public bool Required { get; init; }

    public string? DefaultValue { get; init; }
}

public sealed class GpProcessReleaseLockException : Exception
{
    public GpProcessReleaseLockException(IReadOnlyList<string> errors)
        : base("Invalid GP process release lock: " + string.Join("; ", errors))
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

internal static partial class LockPatterns
{
    public static readonly Regex Sha256 = Sha256Regex();
    public static readonly Regex SemVer = SemVerRegex();
    public static readonly Regex ProcessName = ProcessNameRegex();
    public static readonly Regex Repository = RepositoryRegex();
    public static readonly Regex GitSha = GitShaRegex();
    public static readonly Regex DescriptorPath = DescriptorPathRegex();
    public static readonly Regex ImageReference = ImageReferenceRegex();
    public static readonly Regex WorkflowVersion = WorkflowVersionRegex();
    public static readonly Regex ConfigurationName = ConfigurationNameRegex();
    public static readonly Regex ConfigurationReference = ConfigurationReferenceRegex();
    public static readonly Regex JobDefinitionName = JobDefinitionNameRegex();
    public static readonly Regex ArtifactName = ArtifactNameRegex();
    public static readonly Regex GeneratedAt = GeneratedAtRegex();

    public static bool TryParseGeneratedAt(string value, out DateTimeOffset instant)
        => DateTimeOffset.TryParseExact(value,
            ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out instant);

    [GeneratedRegex("^sha256:[0-9a-f]{64}$")]
    private static partial Regex Sha256Regex();

    [GeneratedRegex("^(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)(-[0-9A-Za-z.-]+)?$")]
    private static partial Regex SemVerRegex();

    [GeneratedRegex("^[a-z][a-z0-9-]{1,62}$")]
    private static partial Regex ProcessNameRegex();

    [GeneratedRegex("^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepositoryRegex();

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex GitShaRegex();

    [GeneratedRegex("^[^ ]+\\.ya?ml$")]
    private static partial Regex DescriptorPathRegex();

    [GeneratedRegex("^[a-z0-9.-]+(:[0-9]+)?/[a-z0-9._/-]+@sha256:[0-9a-f]{64}$")]
    private static partial Regex ImageReferenceRegex();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex WorkflowVersionRegex();

    [GeneratedRegex("^[A-Z][A-Z0-9_]{0,63}$")]
    private static partial Regex ConfigurationNameRegex();

    [GeneratedRegex("^(aws:secretsmanager:|azure:keyvault:|ref:)[^ ]+$")]
    private static partial Regex ConfigurationReferenceRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,128}$")]
    private static partial Regex JobDefinitionNameRegex();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex ArtifactNameRegex();

    [GeneratedRegex("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\\.[0-9]+)?Z$")]
    private static partial Regex GeneratedAtRegex();
}
