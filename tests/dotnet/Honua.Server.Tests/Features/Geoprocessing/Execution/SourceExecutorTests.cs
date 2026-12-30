// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class SourceExecutorTests
{
    private const string DataUriPrefix = "data:application/geo+json;base64,";

    [UnitTest]
    public async Task GeoJsonSource_InlineDocument_ParsesFeatures()
    {
        var executor = new GeoJsonSourceExecutor(Options());
        const string inline = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"a"}},
          {"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]},"properties":{"name":"b"}}
        ]}
        """;

        var (status, uri) = await RunAsync(
            executor, GeoJsonSourceExecutor.HandledProcessId, ("inline", inline));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2);
        features[0].Attributes.GetOptionalValue("name").Should().Be("a");
    }

    [UnitTest]
    public async Task GeoJsonSource_FromDataUri_RoundTrips()
    {
        var executor = new GeoJsonSourceExecutor(Options());
        var collection = new FeatureCollection
        {
            new Feature(
                NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory(4326).CreatePoint(new Coordinate(7, 8)),
                new AttributesTable { { "k", "v" } })
        };
        var json = new GeoJsonWriter().Write(collection);
        var dataUri = DataUriPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

        var (status, uri) = await RunAsync(
            executor, GeoJsonSourceExecutor.HandledProcessId, ("input", dataUri));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(1);
        features[0].Attributes.GetOptionalValue("k").Should().Be("v");
    }

    [UnitTest]
    public async Task GeoJsonSource_NoInput_FailsCleanly()
    {
        var executor = new GeoJsonSourceExecutor(Options());
        var (status, _) = await RunAsync(executor, GeoJsonSourceExecutor.HandledProcessId);
        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task CsvSource_LonLatColumns_DerivesPointGeometry()
    {
        var executor = new CsvSourceExecutor(Options());
        const string inline = "name,lon,lat\nalpha,10,20\nbeta,30,40\n";

        var (status, uri) = await RunAsync(
            executor, CsvSourceExecutor.HandledProcessId, ("inline", inline));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2);
        var point = features[0].Geometry as Point
            ?? throw new InvalidOperationException("The derived geometry must be a Point.");
        point.X.Should().BeApproximately(10, 1e-9);
        point.Y.Should().BeApproximately(20, 1e-9);
        features[0].Attributes.GetOptionalValue("name").Should().Be("alpha");
    }

    [UnitTest]
    public async Task CsvSource_WktColumn_ParsesGeometry()
    {
        var executor = new CsvSourceExecutor(Options());
        const string inline = "id,wkt\n1,\"POINT (5 6)\"\n";

        var (status, uri) = await RunAsync(
            executor, CsvSourceExecutor.HandledProcessId, ("inline", inline));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(1);
        var point = features[0].Geometry as Point;
        point!.X.Should().BeApproximately(5, 1e-9);
        features[0].Attributes.GetOptionalValue("id").Should().Be("1");
    }

    [UnitTest]
    public async Task CsvSource_NoInline_FailsCleanly()
    {
        var executor = new CsvSourceExecutor(Options());
        var (status, _) = await RunAsync(executor, CsvSourceExecutor.HandledProcessId);
        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task CsvSource_NonFiniteLonLat_ProducesNullGeometryInsteadOfFailingSerialization()
    {
        var executor = new CsvSourceExecutor(Options());
        const string inline = "name,lon,lat\nbad,NaN,20\ninf,Infinity,10\nhuge,1e400,5\nok,10,20\n";

        var (status, uri) = await RunAsync(
            executor, CsvSourceExecutor.HandledProcessId, ("inline", inline));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(4);
        features[0].Geometry.Should().BeNull();
        features[1].Geometry.Should().BeNull();
        features[2].Geometry.Should().BeNull();
        features[3].Geometry.Should().BeOfType<Point>();
    }

    [UnitTest]
    public async Task CsvSource_TabDelimiter_ParsesColumns()
    {
        var executor = new CsvSourceExecutor(Options());
        const string inline = "name\tlon\tlat\nalpha\t10\t20\n";

        var (status, uri) = await RunAsync(
            executor, CsvSourceExecutor.HandledProcessId, ("inline", inline), ("delimiter", "\t"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().ContainSingle();
        features[0].Attributes.GetOptionalValue("name").Should().Be("alpha");
        var point = features[0].Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().BeApproximately(10, 1e-9);
        point.Y.Should().BeApproximately(20, 1e-9);
    }

    [UnitTest]
    public async Task CsvSource_MultiCharacterDelimiter_FailsAsInvalidInput()
    {
        var executor = new CsvSourceExecutor(Options());
        const string inline = "name,lon,lat\nalpha,10,20\n";

        var result = await ExecuteAsync(
            executor, CsvSourceExecutor.HandledProcessId, ("inline", inline), ("delimiter", "||"));

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
        result.ErrorMessage.Should().Contain("delimiter");
    }

    [UnitTest]
    public async Task CsvSource_WktWithExplicitSrid_SetsFeatureSrid()
    {
        var executor = new CsvSourceExecutor(Options());
        const string inline = "id,wkt\n1,\"POINT (500000 4500000)\"\n";

        var result = await ExecuteAsync(
            executor, CsvSourceExecutor.HandledProcessId, ("inline", inline), ("srid", "32633"));

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        FeatureCollectionArtifact.TryParseDataUri(result.Uri, out var parsed, out var error).Should().BeTrue(error);
        parsed.Should().ContainSingle();
        parsed[0].Geometry!.SRID.Should().Be(32633);
    }

    [UnitTest]
    public async Task CsvSource_EwktWithSridPrefix_SetsFeatureSrid()
    {
        var executor = new CsvSourceExecutor(Options());
        const string inline = "id,wkt\n1,\"SRID=3857;POINT (1000 2000)\"\n";

        var result = await ExecuteAsync(
            executor, CsvSourceExecutor.HandledProcessId, ("inline", inline));

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        FeatureCollectionArtifact.TryParseDataUri(result.Uri, out var parsed, out var error).Should().BeTrue(error);
        parsed.Should().ContainSingle();
        parsed[0].Geometry!.SRID.Should().Be(3857);
    }

    [UnitTest]
    public async Task CsvSource_QuotedMultilineField_RemainsSingleFeature()
    {
        var executor = new CsvSourceExecutor(Options());
        const string inline = "name,note,lon,lat\nalpha,\"line1\nline2\",10,20\nbeta,\"ok\",30,40\n";

        var (status, uri) = await RunAsync(
            executor, CsvSourceExecutor.HandledProcessId, ("inline", inline));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2);
        features[0].Attributes.GetOptionalValue("note").Should().Be("line1\nline2");
        features[1].Attributes.GetOptionalValue("name").Should().Be("beta");
    }

    [UnitTheory]
    [InlineData("NOT A GEOMETRY")]
    [InlineData("POINT (1 2)\ufffd")]
    public async Task CsvSource_InvalidWkt_EmitsWarning(string wkt)
    {
        var executor = new CsvSourceExecutor(Options());
        var inline = $"id,wkt\n1,\"{wkt}\"\n2,\"POINT (1 2)\"\n";

        var result = await ExecuteAsync(
            executor, CsvSourceExecutor.HandledProcessId, ("inline", inline), ("srid", "4326"));

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
        result.Warnings.Should().ContainSingle(w => w.Contains("1 CSV row(s) had invalid WKT", StringComparison.Ordinal));
    }

    [UnitTheory]
    [InlineData("name,x\nalpha,42\n", "x", "42")]
    [InlineData("name,y\nalpha,99\n", "y", "99")]
    [InlineData("name,long\nalpha,123\n", "long", "123")]
    [InlineData("name,lon\nalpha,10\n", "lon", "10")]
    [InlineData("name,lat\nalpha,20\n", "lat", "20")]
    public async Task CsvSource_UnpairedCoordinateColumn_IsPreservedAsAttribute(
        string inline,
        string columnName,
        string expectedValue)
    {
        var executor = new CsvSourceExecutor(Options());

        var (status, uri) = await RunAsync(
            executor, CsvSourceExecutor.HandledProcessId, ("inline", inline));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().ContainSingle();
        features[0].Geometry.Should().BeNull();
        features[0].Attributes.GetOptionalValue(columnName).Should().Be(expectedValue);
    }

    [UnitTest]
    public async Task CsvSource_WktWithUnpairedLon_PreservesLonAttribute()
    {
        var executor = new CsvSourceExecutor(Options());
        const string inline = "name,lon,wkt\nalpha,10,\"POINT (1 2)\"\n";

        var (status, uri) = await RunAsync(
            executor, CsvSourceExecutor.HandledProcessId, ("inline", inline));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var features = ReadFeatures(uri!);
        features.Should().ContainSingle();
        features[0].Geometry.Should().BeOfType<Point>();
        features[0].Attributes.GetOptionalValue("lon").Should().Be("10");
    }

    [UnitTheory]
    [InlineData("name,note\na,\"open\nb,two\nc,three\n")]
    [InlineData("name,note\na,\"open\nb,\"two\"\nc,three\n")]
    [InlineData("name,note\n\"a,one\n\"b\",two\nc,three\n")]
    public async Task CsvSource_UnbalancedQuote_IsRefusedInsteadOfSwallowingRows(string inline)
    {
        var (status, uri, isRetryable, error, _) = await ExecuteAsync(
            new CsvSourceExecutor(Options()), CsvSourceExecutor.HandledProcessId, ("inline", inline));

        status.Should().Be(ExecutionJobStatus.Failed);
        uri.Should().BeNull();
        isRetryable.Should().BeFalse();
        error.Should().Contain("line 2").And.Contain("quote");
    }

    [UnitTest]
    public async Task CsvSource_ByteOrderMarkBeforeAQuotedHeader_KeepsColumnsAligned()
    {
        var (status, uri) = await RunAsync(
            new CsvSourceExecutor(Options()), CsvSourceExecutor.HandledProcessId,
            ("inline", "\uFEFF\"name, full\",\"lon\",\"lat\"\n\"a, b\",\"1\",\"2\"\n"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        var feature = ReadFeatures(uri!).Should().ContainSingle().Which;
        feature.Attributes.GetOptionalValue("name, full").Should().Be("a, b");
        feature.Geometry.Should().BeOfType<Point>().Which.X.Should().Be(1);
    }

    [UnitTheory]
    [InlineData("name,note\na,5\" pipe\nb,two\n", "5\" pipe")]
    [InlineData("name,note\na,\"one, two\"\nb,two\n", "one, two")]
    [InlineData("name,note\na, \"one, two\"\nb,two\n", " one, two")]
    [InlineData("name,note\na,\"line one\nline two\"\nb,two\n", "line one\nline two")]
    [InlineData("name,note\r\na,\"line one\r\nline two\"  \r\nb,two\r\n", "line one\r\nline two  ")]
    [InlineData("name,note\na,\"say \"\"hi\"\"\"\nb,two\n", "say \"hi\"")]
    [InlineData("name,note\na,\"Ann\" Lee\nb,two\n", "Ann Lee")]
    public async Task CsvSource_QuotesThatDoNotHideRows_KeepEveryRow(string inline, string expectedNote)
    {
        var (status, uri) = await RunAsync(
            new CsvSourceExecutor(Options()), CsvSourceExecutor.HandledProcessId, ("inline", inline));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Select(feature => feature.Attributes.GetOptionalValue("note")).Should().Equal(expectedNote, "two");
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static IOptionsMonitor<GeoprocessingExecutorOptions> Options()
    {
        var options = new GeoprocessingExecutorOptions
        {
            MaxArtifactBytes = 50L * 1024L * 1024L,
            ResultRetention = TimeSpan.FromDays(7)
        };
        var monitor = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        monitor.CurrentValue.Returns(options);
        return monitor;
    }

    private static List<IFeature> ReadFeatures(string dataUri)
    {
        var bytes = Convert.FromBase64String(dataUri[DataUriPrefix.Length..]);
        var json = Encoding.UTF8.GetString(bytes);
        return new GeoJsonReader().Read<FeatureCollection>(json).ToList();
    }

    private static async Task<(ExecutionJobStatus Status, string? Uri)> RunAsync(
        IJobExecutor executor,
        string processId,
        params (string Name, string Value)[] inputs)
    {
        var (status, uri, _, _, _) = await ExecuteAsync(executor, processId, inputs);
        return (status, uri);
    }

    private static async Task<(ExecutionJobStatus Status, string? Uri, bool IsRetryable, string? ErrorMessage, IReadOnlyList<string> Warnings)> ExecuteAsync(
        IJobExecutor executor,
        string processId,
        params (string Name, string Value)[] inputs)
    {
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-test");
        string? publishedUri = null;
        context
            .When(c => c.PublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => publishedUri = call.ArgAt<string>(0));

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = processId,
            ["protocolProcessId"] = processId,
        };

        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        foreach (var (name, value) in inputs)
        {
            parameters[prefix + name] = value;
        }

        var record = new ExecutionJobRecord
        {
            OperationId = "op-test",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoprocessing:test",
                Parameters = parameters
            }
        };

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);
        return (result.Status, publishedUri, result.IsRetryable, result.ErrorMessage, result.Warnings ?? []);
    }
}
