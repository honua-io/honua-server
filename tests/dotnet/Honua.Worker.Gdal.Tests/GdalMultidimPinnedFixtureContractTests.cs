// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Raster.Multidimensional.Services;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Formats;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Honua.Worker.Gdal.Tests;

[Protocol(ProtocolNames.Infrastructure)]
[Operation(Operations.TestInfrastructure)]
public sealed class GdalMultidimPinnedFixtureContractTests
{
    internal const string PinnedNetCdfSha256 = "35d78825346315fefec903073428df9096738fb1f06396b755e5423d75b8ddd0";

    private const string FixtureFileName = "sea-surface-temperature-groups.nc";

    [UnitTest]
    public void PinnedNetCdfFixture_MatchesSha256AndCapturedGdalEnvelopeMapsGroupsAndConventions()
    {
        var fixtureDir = ResolveFixtureDirectory();
        var ncPath = Path.Join(fixtureDir, FixtureFileName);
        ComputeSha256Hex(ncPath).Should().Be(PinnedNetCdfSha256);

        var envelopeJson = File.ReadAllText(Path.Join(fixtureDir, "gdal-scan-envelope.json"));
        using var doc = JsonDocument.Parse(envelopeJson);
        var root = doc.RootElement;

        var metadata = GdalMultidimensionalMetadataMapper.Map(
            root.GetProperty("mdiminfo").GetRawText(),
            MultidimensionalCoverageFormat.NetCdf4,
            []);
        metadata = GdalInfoCoverageEnricher.Enrich(metadata, root.GetProperty("info").GetRawText()) with
        {
            YAxisAscending = root.GetProperty("yAxisAscending").GetBoolean(),
            HasYAxisOrientation = true,
        };

        AssertMappedMetadata(metadata);
    }

    [GdalCliFact("gdalmdiminfo", "gdalmdimtranslate", "gdalinfo")]
    public async Task Execute_PinnedNetCdfFixture_RunsHostGdalAndDecodesExactSubset()
    {
        var runner = new ProcessGdalCommandRunner(
            Options.Create(new GdalHardeningOptions()),
            Options.Create(new AwsS3Options()),
            Options.Create(new AzureBlobOptions()),
            NullLogger<ProcessGdalCommandRunner>.Instance);

        await ExecuteAndVerifyPinnedNetCdfAsync(_ => runner);
    }

    [IntegrationTest]
    [Trait("Category", "RasterExecutionProof")]
    public async Task Execute_PinnedNetCdfFixture_RunsPinnedContainerGdalAndDecodesExactSubset()
    {
        await ExecuteAndVerifyPinnedNetCdfAsync(GdalProofRuntime.CreateRunner);
    }

    private static async Task ExecuteAndVerifyPinnedNetCdfAsync(Func<string, IGdalCommandRunner> createRunner)
    {
        var scratch = GdalCli.NewScratch("honua-multidim-pinned-contract");
        try
        {
            var ncPath = StageFixtureFile(scratch);
            ComputeSha256Hex(ncPath).Should().Be(PinnedNetCdfSha256);

            var artifact = await RunExecutorAsync(createRunner(scratch), scratch);
            using var envelope = JsonDocument.Parse(artifact);
            var metadata = MapEnvelope(envelope.RootElement);
            AssertMappedMetadata(metadata);

            var zarrRootPath = envelope.RootElement.GetProperty("zarr").GetProperty("rootPath").GetString()!;
            zarrRootPath.Should().Be("sea-surface-temperature-groups.nc.zarr");
            await AssertDerivedZarrSubsetValuesAsync(Path.Join(scratch, zarrRootPath));
        }
        finally
        {
            GdalCli.CleanupScratch(scratch);
        }
    }

    private static string StageFixtureFile(string scratch)
    {
        Directory.CreateDirectory(scratch);
        var source = Path.Join(ResolveFixtureDirectory(), FixtureFileName);
        var target = Path.Join(scratch, FixtureFileName);
        File.Copy(source, target, overwrite: true);
        return target;
    }

    private static async Task<string> RunExecutorAsync(IGdalCommandRunner runner, string scratch)
    {
        var opts = new GdalWorkerOptions
        {
            ScratchRoot = scratch,
            LocalCoverageRoot = scratch,
            ToolTimeout = TimeSpan.FromMinutes(2),
        };
        var executor = new GdalMultidimCoverageMetadataJobExecutor(
            runner,
            GdalJobFactory.OptionsMonitor(opts),
            NullLogger<GdalMultidimCoverageMetadataJobExecutor>.Instance);
        var job = GdalJobFactory.Job(
            GdalMultidimCoverageMetadataJobExecutor.HandledProcessId,
            ("provider", "Local"),
            ("bucket", scratch),
            ("objectKey", FixtureFileName));
        var context = new RecordingJobExecutionContext(job.OperationId);

        var result = await executor.ExecuteAsync(job, context, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        return Encoding.UTF8.GetString(GdalCli.DecodeDataUri(context.Artifacts.Should().ContainSingle().Subject));
    }

    private static MultidimensionalCoverageMetadata MapEnvelope(JsonElement root)
    {
        var metadata = GdalMultidimensionalMetadataMapper.Map(
            root.GetProperty("mdiminfo").GetRawText(),
            MultidimensionalCoverageFormat.NetCdf4,
            []);
        if (root.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object)
        {
            metadata = GdalInfoCoverageEnricher.Enrich(metadata, info.GetRawText());
        }

        if (root.TryGetProperty("yAxisAscending", out var ascending)
            && ascending.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            metadata = metadata with { YAxisAscending = ascending.GetBoolean(), HasYAxisOrientation = true };
        }

        return metadata;
    }

    private static void AssertMappedMetadata(MultidimensionalCoverageMetadata metadata)
    {
        metadata.Srid.Should().Be(4326);
        metadata.YAxisAscending.Should().BeTrue();
        metadata.HasYAxisOrientation.Should().BeTrue();
        metadata.Extent.Should().NotBeNull();
        metadata.Extent!.Value.XMin.Should().BeApproximately(-122.525, 1e-6);
        metadata.Extent!.Value.YMin.Should().BeApproximately(37.675, 1e-6);
        metadata.Temporal.Should().NotBeNull();
        metadata.Temporal!.StepCount.Should().Be(2);
        metadata.Groups.Should().HaveCount(2);
        metadata.Groups!.Select(g => g.Path).Should().Equal("/", "/diagnostics");
        metadata.Variables.Select(v => v.FullName).Should().Equal("/sea_surface_temperature", "/diagnostics/quality_flag");
        metadata.Conventions!.CfVersion.Should().Be("1.8");
        metadata.Conventions.Crs!.Code.Should().Be("4326");
        metadata.Conventions.Temporal!.Calendar.Should().Be("gregorian");
        metadata.Conventions.Temporal.Units.Should().Be("hours since 2024-01-01 00:00:00");
    }

    private static async Task AssertDerivedZarrSubsetValuesAsync(string zarrDir)
    {
        var objects = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(zarrDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(zarrDir, file).Replace('\\', '/');
            objects["derived/" + rel] = File.ReadAllBytes(file);
        }

        var reader = new InMemoryZarrRangeReader(objects);
        var metadata = await new ZarrMetadataExtractor().ReadMetadataAsync(reader, "local", "derived");
        var subsetReader = new ZarrSubsetReader();

        var t1 = await ReadFloatSliceAsync(subsetReader, reader, (metadata, [1, 1, 1], [2, 3, 3]));
        t1.Should().Equal(30f, 29f, 26f, 25f);

        var t0 = await ReadFloatSliceAsync(subsetReader, reader, (metadata, [0, 1, 1], [1, 3, 3]));
        t0.Should().Equal(15f, 16f, 19f, 20f);

        var nodata = await ReadFloatSliceAsync(subsetReader, reader, (metadata, [0, 0, 0], [1, 1, 1]));
        nodata.Should().Equal(-9999f);
    }

    private static async Task<float[]> ReadFloatSliceAsync(
        ZarrSubsetReader subsetReader,
        ICloudRangeReader reader,
        (ZarrStoreMetadata Metadata, int[] Start, int[] Stop) slice)
    {
        var result = await subsetReader.ReadSubsetAsync(new ZarrSubsetReadParameters
        {
            Reader = reader,
            Bucket = "local",
            RootPath = "derived",
            Metadata = slice.Metadata,
            Request = new ZarrSubsetRequest
            {
                Variable = "sea_surface_temperature",
                Start = slice.Start,
                Stop = slice.Stop,
            },
        });

        var values = new float[result.Data.Length / sizeof(float)];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = BitConverter.Int32BitsToSingle(
                BinaryPrimitives.ReadInt32LittleEndian(result.Data.AsSpan(i * sizeof(float), sizeof(float))));
        }

        return values;
    }

    private static string ResolveFixtureDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Join(dir.FullName, "Honua.sln")))
            {
                return Path.Join(dir.FullName, "tests", "fixtures", "raster", "multidim");
            }
        }

        throw new DirectoryNotFoundException("Could not locate Honua.sln for multidimensional fixture.");
    }

    private static string ComputeSha256Hex(string path)
        => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
}
