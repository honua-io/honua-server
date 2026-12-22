// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Geoprocessing.Diagnostics;
using Xunit;

namespace Honua.Geoprocessing.Cli.Tests;

[Collection(GpCliEndToEndTests.CollectionName)]
[global::Xunit.Trait("Tier", "Fast")]
public sealed class GpReproduceCommandTests : IDisposable
{
    // geometry.buffer inputs mirror GpCliEndToEndTests: buffer POINT(0 0) by 10 in EPSG:4326.
    private const string PointWkbBase64 = "AQEAAAAAAAAAAAAAAAAAAAAAAAAA";

    private const string WrongHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private const string Credential = "https://analyst:s3cret-token@db.internal/honua";

    private readonly string _root = Path.Join(Path.GetTempPath(), "honua-gp-reproduce-" + Guid.NewGuid().ToString("N"));

    public GpReproduceCommandTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort; the temp directory is per-test.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort; the temp directory is per-test.
        }
    }

    [Fact]
    public async Task RunAsync_Reproduce_AuthorizedExportedInputs_ReproducesSuccess()
    {
        var bundle = WriteBundle(SuccessInputs(), errorCode: null);

        var (exit, stdout, stderr) = await InvokeAsync("reproduce", bundle);

        exit.Should().Be(0, stdout + stderr);
        stdout.Should().Contain("process : geometry.buffer");
        stdout.Should().Contain("status  : Succeeded");
        stdout.Should().Contain("outcome : reproduced recorded success");
        stderr.Should().NotContain("reproduced recorded failure");
    }

    [Fact]
    public async Task RunAsync_Reproduce_MissingInput_RefusesWithTheMissingName()
    {
        var bundle = WriteBundle(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["parcels"] = "not-exported" },
            errorCode: null,
            omitId: "parcels");

        var (exit, stdout, stderr) = await InvokeAsync("reproduce", bundle);

        exit.Should().NotBe(0);
        stderr.Should().Contain("input 'parcels'").And.Contain("actual missing");
        stdout.Should().NotContain("reproduced");
        stderr.Should().NotContain("reproduced");
    }

    [Fact]
    public async Task RunAsync_Reproduce_HashMismatch_RefusesBeforeRunning()
    {
        var bundle = WriteBundle(SuccessInputs(), errorCode: null, mismatchId: "wkb");
        var actual = Sha(PointWkbBase64);

        var (exit, stdout, stderr) = await InvokeAsync("reproduce", bundle);

        exit.Should().NotBe(0);
        stderr.Should().Contain("input 'wkb'").And.Contain("expected sha256 " + WrongHash).And.Contain("actual " + actual);
        stdout.Should().NotContain("reproduced");
    }

    [Fact]
    public async Task RunAsync_Reproduce_OldBundleWithoutEvidence_RefusesAsIncomplete()
    {
        var json = """
            {
              "schemaVersion": "1.0",
              "contentClassification": "internal",
              "consent": { "redactionAcknowledged": true, "shareWithSupport": false },
              "envelopes": [ { "method": "GET", "normalizedPath": "/api/v1/jobs/{id}" } ]
            }
            """;
        var path = Path.Join(_root, "old-bundle.json");
        await File.WriteAllTextAsync(path, json);

        var document = GpDiagnosticBundleDocument.Parse(json);
        document.SchemaVersion.Should().Be("1.0");
        document.Evidence.Should().BeNull();

        var (exit, _, stderr) = await InvokeAsync("reproduce", path);

        exit.Should().NotBe(0);
        stderr.Should().Contain("bundle loaded").And.Contain("schemaVersion 1.0").And.Contain("incomplete");
        stderr.Should().Contain("gpEvidence");
        stderr.Should().NotContain("not valid JSON");
    }

    [Fact]
    public async Task RunAsync_Reproduce_CredentialLookingInput_RefusesBeforeRunning()
    {
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["source"] = Credential,
        };
        var bundle = WriteBundle(inputs, errorCode: null, referenceId: "source", reference: Credential);

        var (exit, stdout, stderr) = await InvokeAsync("reproduce", bundle);

        exit.Should().NotBe(0);
        stderr.Should().Contain("credential");
        stderr.Should().NotContain("s3cret-token");
        stdout.Should().NotContain("s3cret-token").And.NotContain("reproduced");
    }

    [Fact]
    public async Task RunAsync_Reproduce_RecordedNativeFailure_ReportsReproducedOutcome()
    {
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["wkb"] = PointWkbBase64,
            ["srid"] = "4326",
            ["distance"] = "0",
        };
        var bundle = WriteBundle(inputs, errorCode: "Invalid buffer inputs");

        var (exit, stdout, stderr) = await InvokeAsync("reproduce", bundle);

        exit.Should().Be(0, stdout + stderr);
        stdout.Should().Contain("status  : Failed");
        stdout.Should().Contain("outcome : reproduced recorded failure");
        stdout.Should().Contain("code    : Invalid buffer inputs");
        stdout.Should().Contain("Invalid buffer inputs");
        stdout.Should().NotContain("status  : Succeeded");
        stdout.Should().NotContain("reproduced recorded success");
        stderr.Should().NotContain("was not reproduced");
    }

    [Fact]
    public async Task RunAsync_Reproduce_ExplicitEmptyInput_IsNotReportedMissing()
    {
        var inputs = SuccessInputs();
        inputs["note"] = "";
        var bundle = WriteBundle(inputs, errorCode: null);

        var (exit, stdout, stderr) = await InvokeAsync("reproduce", bundle);

        exit.Should().Be(0, stdout + stderr);
        stderr.Should().NotContain("actual missing");
        stdout.Should().Contain("outcome : reproduced recorded success");
    }

    [Fact]
    public async Task RunAsync_Reproduce_GeoJsonInline_PassesTheDocumentRatherThanBase64()
    {
        const string geoJson = """{"type":"FeatureCollection","features":[{"type":"Feature","geometry":{"type":"Point","coordinates":[0,0]},"properties":{}}]}""";
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal) { ["inline"] = geoJson };
        var mediaTypes = new Dictionary<string, string>(StringComparer.Ordinal) { ["inline"] = "application/geo+json" };
        var bundle = WriteBundle(inputs, errorCode: null, processId: "source.geojson", mediaTypes: mediaTypes);

        var (exit, stdout, stderr) = await InvokeAsync("reproduce", bundle);

        exit.Should().Be(0, stdout + stderr);
        stdout.Should().Contain("process : source.geojson");
        stdout.Should().Contain("outcome : reproduced recorded success");
        stderr.Should().NotContain("Invalid source.geojson");
    }

    [Fact]
    public void ToParameter_SourceOgrJsonMediaType_PassesBase64Bytes()
    {
        var json = """{"type":"FeatureCollection","features":[]}"""u8.ToArray();
        var encoded = GpReproduceCommand.ToParameter(
            "source.ogr",
            new GpDiagnosticInput { Id = "source", MediaType = "application/json" },
            json);

        encoded.Should().Be(Convert.ToBase64String(json));
        encoded.Should().NotBe(Encoding.UTF8.GetString(json));
    }

    [Fact]
    public void ToParameter_SourceGeoJsonDataUri_StaysTheRawUri()
    {
        const string dataUri = "data:application/geo+json;base64,eyJ0eXBlIjoiRmVhdHVyZUNvbGxlY3Rpb24ifQ==";
        var encoded = GpReproduceCommand.ToParameter(
            "source.geojson",
            new GpDiagnosticInput { Id = "input", MediaType = "application/geo+json" },
            Encoding.UTF8.GetBytes(dataUri));

        encoded.Should().Be(dataUri);
    }

    [Fact]
    public void ToParameter_GeometryBufferWkbText_IsNotReencoded()
    {
        var encoded = GpReproduceCommand.ToParameter(
            "geometry.buffer",
            new GpDiagnosticInput { Id = "wkb", MediaType = "text/plain" },
            Encoding.UTF8.GetBytes(PointWkbBase64));

        encoded.Should().Be(PointWkbBase64);
    }

    private string WriteBundle(
        IReadOnlyDictionary<string, string> inputs,
        string? errorCode,
        string? omitId = null,
        string? mismatchId = null,
        string? referenceId = null,
        string? reference = null,
        string processId = "geometry.buffer",
        Dictionary<string, string>? mediaTypes = null)
    {
        var inputNodes = new JsonArray();
        var included = new JsonArray();
        foreach (var (id, text) in inputs)
        {
            var hash = string.Equals(id, mismatchId, StringComparison.Ordinal) ? WrongHash : Sha(text);
            var mediaType = mediaTypes is not null && mediaTypes.TryGetValue(id, out var declared) ? declared : "text/plain";
            var input = new JsonObject
            {
                ["id"] = id,
                ["role"] = "input",
                ["mediaType"] = mediaType,
                ["byteSize"] = Encoding.UTF8.GetByteCount(text),
                ["sha256"] = hash,
            };
            if (string.Equals(id, referenceId, StringComparison.Ordinal) && reference is not null)
            {
                input["reference"] = reference;
            }

            inputNodes.Add(input);
            if (string.Equals(id, omitId, StringComparison.Ordinal))
            {
                continue;
            }

            included.Add(new JsonObject
            {
                ["id"] = id,
                ["contentIncluded"] = true,
                ["byteSize"] = Encoding.UTF8.GetByteCount(text),
                ["sha256"] = hash,
                ["contentSha256"] = Sha(text),
                ["redactionApplied"] = false,
                ["contentBase64"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
            });
        }

        var evidence = new JsonObject
        {
            ["schema"] = "honua.gp-diagnostic-evidence/v1",
            ["jobId"] = "job-6220",
            ["inputDataIncluded"] = included.Count > 0,
            ["dependencies"] = new JsonArray
            {
                new JsonObject { ["name"] = processId },
            },
            ["artifactsState"] = "none",
            ["inputs"] = inputNodes,
        };
        if (included.Count > 0)
        {
            evidence["inputExport"] = new JsonObject
            {
                ["authorizedBy"] = "ada@honua.io",
                ["authorizedAt"] = "2026-10-27T18:40:00Z",
                ["included"] = included,
            };
        }

        if (errorCode is not null)
        {
            evidence["error"] = new JsonObject
            {
                ["message"] = "Invalid buffer inputs: invalid input 'distance'; expected a finite number greater than zero",
                ["classification"] = "execution_failed",
                ["errorCode"] = errorCode,
            };
        }

        var document = new JsonObject
        {
            ["schemaVersion"] = "1.0",
            ["contentClassification"] = "internal",
            ["consent"] = new JsonObject
            {
                ["redactionAcknowledged"] = true,
                ["shareWithSupport"] = false,
            },
            ["envelopes"] = new JsonArray
            {
                new JsonObject
                {
                    ["method"] = "GET",
                    ["normalizedPath"] = "/api/v1/jobs/{id}",
                },
            },
            ["gpEvidence"] = evidence,
        };

        var path = Path.Join(_root, "bundle-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, document.ToJsonString());
        return path;
    }

    private static Dictionary<string, string> SuccessInputs()
        => new(StringComparer.Ordinal)
        {
            ["wkb"] = PointWkbBase64,
            ["srid"] = "4326",
            ["distance"] = "10",
        };

    private static string Sha(string text)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static async Task<CliResult> InvokeAsync(params string[] args)
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var exit = await GpCli.RunAsync(args);
            return new CliResult(exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    [Fact]
    public async Task RunAsync_Reproduce_OversizedBundleFile_RefusesWithSizeLimit()
    {
        var path = Path.Join(_root, "oversized.json");
        using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            fs.SetLength(GpDiagnosticBundleDocument.MaxDocumentBytes + 1L);
        }

        var (exit, _, stderr) = await InvokeAsync("reproduce", path);

        exit.Should().NotBe(0);
        stderr.Should().Contain("size limit");
    }

    [Fact]
    public async Task ReadBoundedAsync_StreamExceedingLimit_ReturnsTruncatedAndStopsReading()
    {
        var data = new byte[4096];
        Array.Fill(data, (byte)'a');
        using var stream = new MemoryStream(data);

        var (bytes, truncated) = await GpDiagnosticBundleDocument.ReadBoundedAsync(stream, 1024, CancellationToken.None);

        truncated.Should().BeTrue();
        bytes.Length.Should().Be(1024);
        stream.Position.Should().Be(1025);
    }

    [Fact]
    public async Task ReadBoundedAsync_StreamMatchingExactLimit_ReturnsNotTruncated()
    {
        var data = new byte[1024];
        Array.Fill(data, (byte)'a');
        using var stream = new MemoryStream(data);

        var (bytes, truncated) = await GpDiagnosticBundleDocument.ReadBoundedAsync(stream, 1024, CancellationToken.None);

        truncated.Should().BeFalse();
        bytes.Length.Should().Be(1024);
    }

    private readonly record struct CliResult(int ExitCode, string Stdout, string Stderr);
}
