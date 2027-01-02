// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Geoprocessing.Release;
using Xunit;

namespace Honua.Geoprocessing.UnitTests.Features.Geoprocessing.Release;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GpProcessReleaseLockTests
{
    // Verbatim copy of honua-release trunk release/gp-process-locks/buffer-features/75154d7a4ebd.json.
    // Its canonical digest, computed by the Python tool, is the file name.
    private const string CommittedLock = """
        {
          "artifacts": [
            {
              "name": "buffer-features-1.1.0.tar.gz",
              "sha256": "sha256:7777777777777777777777777777777777777777777777777777777777777777",
              "sizeBytes": 18432
            }
          ],
          "compatibility": {
            "serverContractVersion": {
              "maximum": 4,
              "minimum": 3
            }
          },
          "configurationReferences": [
            {
              "name": "HONUA_DATA_BUCKET",
              "reference": "ref:environment/data-bucket"
            }
          ],
          "dependencyLock": {
            "path": "samples/gp-local-dev/uv.lock",
            "sha256": "sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd"
          },
          "generatedAt": "2026-10-15T04:00:00Z",
          "process": {
            "contract": {
              "inputSchemaSha256": "sha256:1111111111111111111111111111111111111111111111111111111111111111",
              "outputSchemaSha256": "sha256:2222222222222222222222222222222222222222222222222222222222222222"
            },
            "entrypoint": "buffer_features:execute",
            "name": "buffer-features",
            "runtime": "python",
            "version": "1.1.0"
          },
          "runtimeImage": {
            "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000",
            "reference": "ghcr.io/honua-io/honua-gp-worker@sha256:0000000000000000000000000000000000000000000000000000000000000000"
          },
          "schema": "honua.gp-process-release-lock/v1",
          "source": {
            "descriptorPath": "samples/gp-local-dev/honua-gp.yaml",
            "repository": "honua-io/honua-samples",
            "sha": "ffffffffffffffffffffffffffffffffffffffff"
          },
          "targets": [
            {
              "chartVersion": "2026.1.0",
              "kind": "kubernetes-job",
              "workerImageDigest": "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc"
            }
          ],
          "validation": {
            "receipts": [
              {
                "name": "golden-tests.junit.xml",
                "sha256": "sha256:9999999999999999999999999999999999999999999999999999999999999999",
                "status": "pass"
              }
            ]
          },
          "workflowVersion": "wf-2026.1-7"
        }
        """;

    private const string CommittedDigest = "sha256:75154d7a4ebdf830a0e68cfe5e2d7a15fbb58ceef02eba73fa6bc92e3ecad747";

    [Theory]
    [InlineData("4294967297")]
    [InlineData("-4294967295")]
    [InlineData("2147483648")]
    public void Parse_RejectsContractWindowIntegerOverflow(string value)
    {
        var json = CommittedLock.Replace("\"minimum\": 3", "\"minimum\": " + value, StringComparison.Ordinal)
            .Replace("\"maximum\": 4", "\"maximum\": " + value, StringComparison.Ordinal);
        var parse = () => GpProcessReleaseLock.Parse(json);
        parse.Should().Throw<GpProcessReleaseLockException>().WithMessage("*Int32*");
    }

    [Fact]
    public void Parse_RejectsImpossibleCalendarDate()
    {
        var json = CommittedLock.Replace("2026-10-15T04:00:00Z", "2026-02-31T04:00:00Z", StringComparison.Ordinal);
        var parse = () => GpProcessReleaseLock.Parse(json);
        parse.Should().Throw<GpProcessReleaseLockException>().WithMessage("*generatedAt*");
    }

    [Fact]
    public void Digest_MatchesTheReleaseRepositoryPythonDigest()
    {
        var lockDocument = GpProcessReleaseLock.Parse(CommittedLock);

        lockDocument.Digest.Should().Be(CommittedDigest);
        lockDocument.ShortDigest.Should().Be("75154d7a4ebd");
    }

    [Fact]
    public void CanonicalJson_HasSortedKeysNoWhitespaceAndRoundTrips()
    {
        var lockDocument = GpProcessReleaseLock.Parse(CommittedLock);

        var canonical = lockDocument.ToCanonicalJson();
        canonical.Should().StartWith("{\"artifacts\":[{\"name\":\"buffer-features-1.1.0.tar.gz\",\"sha256\":");
        canonical.Should().NotContain("\n").And.NotContain(": ");
        var reparsed = GpProcessReleaseLock.Parse(canonical);
        reparsed.ToCanonicalJson().Should().Be(canonical);
        reparsed.Digest.Should().Be(CommittedDigest);
        GpProcessReleaseLock.Parse(lockDocument.ToIndentedJson()).Digest.Should().Be(CommittedDigest);
    }

    [Fact]
    public void IndentedJson_MatchesTheCommittedFileFormatting()
    {
        var lockDocument = GpProcessReleaseLock.Parse(CommittedLock);

        var expected = CommittedLock.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        lockDocument.ToIndentedJson().Trim().Should().Be(expected);
    }

    [Fact]
    public void Parse_RejectsUnknownKeysAndWrongSchema()
    {
        var withExtra = CommittedLock.Replace("\"workflowVersion\": \"wf-2026.1-7\"", "\"workflowVersion\": \"wf-2026.1-7\",\n  \"notes\": \"x\"", StringComparison.Ordinal);
        var act = () => GpProcessReleaseLock.Parse(withExtra);
        act.Should().Throw<GpProcessReleaseLockException>().Which.Errors.Should().Contain("notes is not part of the v1 lock");

        var wrongSchema = CommittedLock.Replace("honua.gp-process-release-lock/v1", "honua.gp-process-release-lock/v99", StringComparison.Ordinal);
        var actSchema = () => GpProcessReleaseLock.Parse(wrongSchema);
        actSchema.Should().Throw<GpProcessReleaseLockException>().Which.Errors.Should().Contain("schema must be honua.gp-process-release-lock/v1 or honua.gp-process-release-lock/v2");
    }

    [Fact]
    public void Validate_NamesEveryOffendingField()
    {
        var lockDocument = GpProcessReleaseLock.Parse(CommittedLock) with
        {
            ConfigurationReferences = [new GpReleaseConfigurationReference { Name = "HONUA_DATA_BUCKET", Reference = "s3://a-real-value" }],
            Targets = [new GpReleaseTarget { Kind = "azure-batch", WorkerImageDigest = "sha256:short" }],
            ValidationReceipts = [],
            GeneratedAt = "2026-10-15 04:00:00",
        };

        var errors = lockDocument.Validate();

        errors.Should().Contain(e => e.Contains("configurationReferences[HONUA_DATA_BUCKET].reference", StringComparison.Ordinal));
        errors.Should().Contain(e => e.Contains("targets[azure-batch].kind", StringComparison.Ordinal));
        errors.Should().Contain(e => e.Contains("targets[azure-batch].workerImageDigest", StringComparison.Ordinal));
        errors.Should().Contain("validation.receipts must hold at least one passed receipt");
        errors.Should().Contain("generatedAt must be yyyy-MM-ddTHH:mm:ssZ");
    }

    [Fact]
    public void Validate_RequiresTheReferenceToEndWithTheDigest()
    {
        var lockDocument = GpProcessReleaseLock.Parse(CommittedLock) with
        {
            RuntimeImage = new GpReleaseRuntimeImage
            {
                Reference = "ghcr.io/honua-io/honua-gp-worker@sha256:0000000000000000000000000000000000000000000000000000000000000000",
                Digest = "sha256:1111111111111111111111111111111111111111111111111111111111111111",
            },
        };

        lockDocument.Validate().Should().Contain("runtimeImage.reference must end with runtimeImage.digest");
    }

    [Fact]
    public void FormatGeneratedAt_IsUtcSecondsWithZ()
    {
        var formatted = GpProcessReleaseLock.FormatGeneratedAt(new DateTimeOffset(2026, 10, 15, 14, 0, 0, TimeSpan.FromHours(-10)));

        formatted.Should().Be("2026-10-16T00:00:00Z");
    }

    [Theory]
    [InlineData("configurationReferences", "1", "configurationReferences[] must be an object")]
    [InlineData("targets", "1", "targets[] must be an object")]
    [InlineData("artifacts", "null", "artifacts[] must be an object")]
    [InlineData("receipts", "\"bad\"", "validation.receipts[] must be an object")]
    public void Parse_RejectsNonObjectArrayEntriesWithLockException(string arrayName, string badElement, string expectedError)
    {
        var root = JsonNode.Parse(CommittedLock)!.AsObject();
        var replacement = new JsonArray(JsonNode.Parse(badElement));
        if (arrayName == "receipts")
        {
            root["validation"]!.AsObject()["receipts"] = replacement;
        }
        else
        {
            root[arrayName] = replacement;
        }

        var parse = () => GpProcessReleaseLock.Parse(root.ToJsonString());

        parse.Should().Throw<GpProcessReleaseLockException>().Which.Errors.Should().Contain(expectedError);
    }

    // Canonical digest computed by Python json.dumps(lock, sort_keys=True, separators=(",", ":"), ensure_ascii=False, allow_nan=False).
    private const string CommittedV2Lock = """
        {
          "artifacts": [
            {
              "name": "hillshade.tif",
              "sha256": "sha256:4444444444444444444444444444444444444444444444444444444444444444",
              "sizeBytes": 1024
            }
          ],
          "compatibility": {
            "serverContractVersion": {
              "maximum": 1,
              "minimum": 1
            }
          },
          "configurationReferences": [],
          "dependencyLock": {
            "path": "requirements.lock",
            "sha256": "sha256:3333333333333333333333333333333333333333333333333333333333333333"
          },
          "generatedAt": "2026-12-11T00:00:00Z",
          "managedPack": {
            "admissionLimits": {
              "estimatedSecondsPerTile": 0.35,
              "fixedStartupOverheadSeconds": 180.0,
              "maxAoiAreaKm2": 500.0,
              "maxEstimatedTiles": 256,
              "pixelResolutionM": 10.0,
              "requiredStacItemCount": 2,
              "tileSizePx": 512
            },
            "executionMode": "baked-pack",
            "gpuResources": {
              "gpuCount": 1,
              "maxRetryAttempts": 2,
              "maxTimeoutSeconds": 1800,
              "memoryMib": 14336,
              "shmMib": 8192,
              "vcpus": 4
            },
            "protocolMetadata": {
              "ogcProcessId": "honua.gpu.raster_ops",
              "title": "GPU Raster Ops"
            },
            "runtimeProfile": "gpu-nvidia"
          },
          "process": {
            "contract": {
              "inputSchemaSha256": "sha256:1111111111111111111111111111111111111111111111111111111111111111",
              "outputSchemaSha256": "sha256:2222222222222222222222222222222222222222222222222222222222222222"
            },
            "entrypoint": "packs.gpu_raster_ops.tool:execute",
            "name": "gpu-raster-ops",
            "runtime": "python",
            "version": "0.2.0"
          },
          "runtimeImage": {
            "digest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            "reference": "123456789012.dkr.ecr.us-west-2.amazonaws.com/honua-worker-nvidia-geoai@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
          },
          "schema": "honua.gp-process-release-lock/v2",
          "source": {
            "descriptorPath": "packs/gpu_raster_ops/pack.yaml",
            "repository": "honua-io/honua-nvidia-packs",
            "sha": "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee"
          },
          "targets": [
            {
              "jobDefinitionName": "honua-gpu",
              "kind": "aws-batch",
              "workerImageDigest": "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            }
          ],
          "validation": {
            "receipts": [
              {
                "name": "gpu-smoke",
                "sha256": "sha256:5555555555555555555555555555555555555555555555555555555555555555",
                "status": "pass"
              }
            ]
          },
          "workflowVersion": "1.0.0"
        }
        """;

    private const string CommittedV2Digest = "sha256:48dfe6f0015070c73ee041622cac1462521e526e6864c4351b423a4b30c44562";

    [Fact]
    public void DigestV2_MatchesPythonCanonicalFloatDigest()
    {
        var lockDocument = GpProcessReleaseLock.Parse(CommittedV2Lock);
        var canonical = lockDocument.ToCanonicalJson();

        canonical.Should().Contain("\"fixedStartupOverheadSeconds\":180.0");
        canonical.Should().Contain("\"maxAoiAreaKm2\":500.0");
        canonical.Should().Contain("\"pixelResolutionM\":10.0");
        canonical.Should().Contain("\"estimatedSecondsPerTile\":0.35");
        lockDocument.Digest.Should().Be(CommittedV2Digest);
        GpProcessReleaseLock.Parse(canonical).Digest.Should().Be(CommittedV2Digest);
        GpProcessReleaseLock.Parse(lockDocument.ToIndentedJson()).Digest.Should().Be(CommittedV2Digest);
    }

    [Theory]
    [InlineData("managedPack", "managedPack is required in honua.gp-process-release-lock/v2 locks")]
    [InlineData("executionMode", "managedPack.executionMode is required")]
    [InlineData("runtimeProfile", "managedPack.runtimeProfile is required")]
    [InlineData("gpuResources", "managedPack.gpuResources is required")]
    [InlineData("gpuResources.shmMib", "managedPack.gpuResources.shmMib is required")]
    [InlineData("admissionLimits", "managedPack.admissionLimits is required")]
    [InlineData("admissionLimits.fixedStartupOverheadSeconds", "managedPack.admissionLimits.fixedStartupOverheadSeconds is required")]
    [InlineData("protocolMetadata", "managedPack.protocolMetadata is required")]
    public void ParseV2_RejectsMissingManagedPackAndImplicitDefaults(string missingPath, string expectedError)
    {
        var root = JsonNode.Parse(CommittedV2Lock)!.AsObject();
        var managedPack = root["managedPack"]!.AsObject();
        switch (missingPath)
        {
            case "managedPack":
                root.Remove("managedPack");
                break;
            case "gpuResources.shmMib":
                managedPack["gpuResources"]!.AsObject().Remove("shmMib");
                break;
            case "admissionLimits.fixedStartupOverheadSeconds":
                managedPack["admissionLimits"]!.AsObject().Remove("fixedStartupOverheadSeconds");
                break;
            default:
                managedPack.Remove(missingPath);
                break;
        }

        var parse = () => GpProcessReleaseLock.Parse(root.ToJsonString());

        parse.Should().Throw<GpProcessReleaseLockException>().Which.Errors.Should().Contain(expectedError);
    }

    [Fact]
    public void CanonicalJsonV2_NormalizesNegativeZeroAndUsesLowercaseExponent()
    {
        var baseLock = GpProcessReleaseLock.Parse(CommittedV2Lock);
        var updated = baseLock with
        {
            ManagedPack = baseLock.ManagedPack! with
            {
                AdmissionLimits = baseLock.ManagedPack.AdmissionLimits with
                {
                    FixedStartupOverheadSeconds = -0.0,
                    EstimatedSecondsPerTile = 1e-5,
                },
            },
        };

        var canonical = updated.ToCanonicalJson();
        canonical.Should().Contain("\"fixedStartupOverheadSeconds\":0.0");
        canonical.Should().Contain("\"estimatedSecondsPerTile\":1e-05");
    }

    [Theory]
    [InlineData("maxAoiAreaKm2", "500")]
    [InlineData("fixedStartupOverheadSeconds", "180")]
    [InlineData("pixelResolutionM", "10")]
    [InlineData("estimatedSecondsPerTile", "0")]
    public void ParseV2_RejectsIntegerSpellingOfFloatAdmissionLimits(string field, string integerJson)
    {
        var root = JsonNode.Parse(CommittedV2Lock)!.AsObject();
        root["managedPack"]!["admissionLimits"]!.AsObject()[field] = JsonNode.Parse(integerJson);

        var parse = () => GpProcessReleaseLock.Parse(root.ToJsonString());

        parse.Should().Throw<GpProcessReleaseLockException>()
            .Which.Errors.Should().Contain($"managedPack.admissionLimits.{field} must be written as a JSON float");
    }

    [Fact]
    public void ParseStoredV2_AcceptsLegacyIntegerSpellingOfFloatAdmissionLimits()
    {
        var root = JsonNode.Parse(CommittedV2Lock)!.AsObject();
        var limits = root["managedPack"]!["admissionLimits"]!.AsObject();
        limits["maxAoiAreaKm2"] = JsonNode.Parse("500");
        limits["fixedStartupOverheadSeconds"] = JsonNode.Parse("180");
        limits["pixelResolutionM"] = JsonNode.Parse("10");
        limits["estimatedSecondsPerTile"] = JsonNode.Parse("0");
        var legacyJson = root.ToJsonString();

        var strictParse = () => GpProcessReleaseLock.Parse(legacyJson);
        strictParse.Should().Throw<GpProcessReleaseLockException>();

        var stored = GpProcessReleaseLock.ParseStored(legacyJson);
        stored.ManagedPack!.AdmissionLimits.MaxAoiAreaKm2.Should().Be(500.0);
        stored.ManagedPack.AdmissionLimits.FixedStartupOverheadSeconds.Should().Be(180.0);
        stored.ManagedPack.AdmissionLimits.PixelResolutionM.Should().Be(10.0);
        stored.ManagedPack.AdmissionLimits.EstimatedSecondsPerTile.Should().Be(0.0);
    }

    [Theory]
    [InlineData("estimatedSecondsPerTile", "-0.0")]
    [InlineData("fixedStartupOverheadSeconds", "-0.0")]
    [InlineData("estimatedSecondsPerTile", "-0.0e0")]
    public void ParseV2_RejectsNegativeZeroInFloatAdmissionLimits(string field, string negativeZeroJson)
    {
        var root = JsonNode.Parse(CommittedV2Lock)!.AsObject();
        root["managedPack"]!["admissionLimits"]!.AsObject()[field] = JsonNode.Parse(negativeZeroJson);
        var json = root.ToJsonString();

        var parse = () => GpProcessReleaseLock.Parse(json);

        parse.Should().Throw<GpProcessReleaseLockException>()
            .Which.Errors.Should().Contain($"managedPack.admissionLimits.{field} must not be negative zero");
    }

    [Theory]
    [InlineData("maxAoiAreaKm2")]
    [InlineData("pixelResolutionM")]
    [InlineData("estimatedSecondsPerTile")]
    [InlineData("fixedStartupOverheadSeconds")]
    public void ParseV2_RejectsAdmissionLimitFloatAtOrAbovePythonExponentBoundary(string field)
    {
        var root = JsonNode.Parse(CommittedV2Lock)!.AsObject();
        root["managedPack"]!["admissionLimits"]!.AsObject()[field] = JsonNode.Parse("1000000000000000.0");

        var parse = () => GpProcessReleaseLock.Parse(root.ToJsonString());

        parse.Should().Throw<GpProcessReleaseLockException>()
            .Which.Errors.Should().Contain(e => e.Contains($"managedPack.admissionLimits.{field}", StringComparison.Ordinal) && e.Contains("1e15", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("required", "managedPack.protocolMetadata.parameters[].required is required")]
    [InlineData("valueType", "managedPack.protocolMetadata.parameters[].valueType is required")]
    public void ParseV2_RejectsImplicitDefaultsInParameterSpecs(string omittedField, string expectedError)
    {
        var root = JsonNode.Parse(CommittedV2Lock)!.AsObject();
        var parameter = new JsonObject
        {
            ["name"] = "aoi_geojson",
            ["required"] = true,
            ["valueType"] = "Text",
        };
        parameter.Remove(omittedField);
        root["managedPack"]!["protocolMetadata"]!.AsObject()["parameters"] = new JsonArray(parameter);

        var parse = () => GpProcessReleaseLock.Parse(root.ToJsonString());

        parse.Should().Throw<GpProcessReleaseLockException>().Which.Errors.Should().Contain(expectedError);
    }

    [Theory]
    [InlineData("weights", "null", "managedPack.weights must be an object")]
    [InlineData("parameters", "null", "managedPack.protocolMetadata.parameters must be an array")]
    [InlineData("outputArtifactKinds", "null", "managedPack.protocolMetadata.outputArtifactKinds must be an array")]
    [InlineData("parameters", "[]", "managedPack.protocolMetadata.parameters must not be empty")]
    [InlineData("outputArtifactKinds", "[]", "managedPack.protocolMetadata.outputArtifactKinds must not be empty")]
    public void ParseV2_RejectsNullOrEmptyDroppedManagedPackMembers(string field, string rawValue, string expectedError)
    {
        var root = JsonNode.Parse(CommittedV2Lock)!.AsObject();
        var target = field == "weights"
            ? root["managedPack"]!.AsObject()
            : root["managedPack"]!["protocolMetadata"]!.AsObject();
        target[field] = JsonNode.Parse(rawValue);

        var parse = () => GpProcessReleaseLock.Parse(root.ToJsonString());

        parse.Should().Throw<GpProcessReleaseLockException>().Which.Errors.Should().Contain(expectedError);
    }
}
