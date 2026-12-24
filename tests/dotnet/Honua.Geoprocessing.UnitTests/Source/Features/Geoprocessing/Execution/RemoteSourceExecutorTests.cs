// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class RemoteSourceExecutorTests
{
    private const string DataUriPrefix = "data:application/geo+json;base64,";

    [UnitTest]
    public async Task RemoteSource_StreamsFeatures_AndPublishesFeatureCollection()
    {
        var fake = new FakeDagFeatureSource("source.ogc-features",
        [
            new DagSourceFeature
            {
                GeometryGeoJson = """{"type":"Point","coordinates":[1,2]}""",
                Attributes = new Dictionary<string, object?> { ["name"] = "a" }
            },
            new DagSourceFeature
            {
                GeometryGeoJson = null,
                Attributes = new Dictionary<string, object?> { ["name"] = "b" }
            }
        ]);

        var (status, uri, captured) = await RunAsync(
            fake,
            ("serviceUrl", "https://example.com/ogc"),
            ("collectionId", "buildings"),
            ("bbox", "0,0,10,10"),
            ("since", "2026-01-01T00:00:00Z"));

        status.Should().Be(ExecutionJobStatus.Succeeded);

        var features = ReadFeatures(uri!);
        features.Should().HaveCount(2);
        features[0].Attributes.GetOptionalValue("name").Should().Be("a");
        features[1].Geometry.Should().BeNull();

        // The executor built the upstream request from the step inputs and passed the
        // watermark through unchanged.
        captured.Should().NotBeNull();
        captured!.ServiceUrl.Should().Be("https://example.com/ogc");
        captured.CollectionId.Should().Be("buildings");
        captured.Bbox.Should().Be("0,0,10,10");
        captured.Since.Should().Be("2026-01-01T00:00:00Z");
    }

    [UnitTest]
    public async Task RemoteSource_PostgisBboxSrid_IsNotReportedAsTheGeometrySrid()
    {
        var fake = new FakeDagFeatureSource("source.postgis",
        [new DagSourceFeature { GeometryGeoJson = """{"type":"Point","coordinates":[12,34]}""",
            Attributes = new Dictionary<string, object?> { ["name"] = "stored point" } }]);
        var resolver = Substitute.For<Honua.Core.Features.Security.Abstractions.ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync("fixture", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("Host=fixture;Database=fixture"));
        var executor = BuildExecutor("source.postgis", fake, services => services.AddSingleton(resolver));
        var (status, uri, _) = await RunExecutorAsync(executor, "source.postgis",
            ("connectionName", "fixture"), ("table", "points"), ("outSrid", "3857"),
            ("bbox", "1000000,3000000,2000000,5000000"));
        status.Should().Be(ExecutionJobStatus.Succeeded);
        using var output = JsonDocument.Parse(Convert.FromBase64String(uri![DataUriPrefix.Length..]));
        output.RootElement.TryGetProperty("srid", out _).Should().BeFalse();
        output.RootElement.GetProperty("honua:spatialReference").GetProperty("state").GetString()
            .Should().Be("unknown", "a table geometry without an SRID is not WGS 84");
        var geometry = ReadFeatures(uri).Single().Geometry;
        geometry.Coordinate.X.Should().Be(12);
        geometry.Coordinate.Y.Should().Be(34);
    }

    [UnitTest]
    public async Task RemoteSource_LayerReadInItsStorageCrs_IsLabelledWithThatCrs()
    {
        var fake = new FakeDagFeatureSource("source.honua-layer",
        [new DagSourceFeature { GeometryGeoJson = """{"type":"Point","coordinates":[6000000,2000000]}""", Srid = 2227,
            Attributes = new Dictionary<string, object?> { ["name"] = "parcel" } }]);

        var (status, uri, _) = await RunAsync(fake, ("layerId", "7"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        using var output = JsonDocument.Parse(Convert.FromBase64String(uri![DataUriPrefix.Length..]));
        var frame = output.RootElement.GetProperty("honua:spatialReference");
        frame.GetProperty("state").GetString().Should().Be("known");
        frame.GetProperty("srid").GetInt32().Should().Be(2227);
        FeatureCollectionArtifact.TryParseDataUri(uri, out var parsed, out _).Should().BeTrue();
        parsed.Single().Geometry.SRID.Should().Be(2227);
        parsed.Single().Geometry.Coordinate.X.Should().Be(6000000);
    }

    [UnitTest]
    public async Task RemoteSource_PermittedPasswordSecretReference_PassesTheResolvedValueToTheSource()
    {
        var fake = new FakeDagFeatureSource("source.ogc-features", []);
        var references = ResolverFor("HONUA_TEST_SOURCE_PASSWORD", "resolved-source-password");
        var executor = BuildExecutor(
            fake.SourceId,
            fake,
            services => services.AddSingleton<IRequestSecretReferenceResolver>(references));

        var (status, _, _) = await RunExecutorAsync(
            executor,
            fake.SourceId,
            ("serviceUrl", "https://example.com/ogc"),
            ("collectionId", "buildings"),
            ("username", "reader"),
            ("passwordSecretReference", "env:HONUA_TEST_SOURCE_PASSWORD"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        fake.LastRequest!.Password!.RevealFor(new Uri("https://example.com/ogc/collections")).Should().Be("resolved-source-password");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("source.wfs", "typeName", "passwordSecretReference")]
    [InlineData("source.ogc-features", "collectionId", "passwordSecretReference")]
    [InlineData(RemoteSourceExecutor.FeatureServiceSourceId, RemoteSourceExecutor.FeatureServiceLayerInput, "passwordSecretReference")]
    [InlineData(RemoteSourceExecutor.FeatureServiceSourceId, RemoteSourceExecutor.FeatureServiceLayerInput, "tokenSecretReference")]
    public async Task RemoteSource_PermittedReference_ReadsTheSourceAtItsBoundOrigin(
        string processId, string selector, string referenceInput)
    {
        var (status, fake) = await RunWithBoundReferenceAsync(
            new SecretSourceCase(processId, selector, referenceInput), "https://example.com");

        status.Should().Be(ExecutionJobStatus.Succeeded);
        fake.LastRequest.Should().NotBeNull();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("source.wfs", "typeName", "passwordSecretReference")]
    [InlineData("source.ogc-features", "collectionId", "passwordSecretReference")]
    [InlineData(RemoteSourceExecutor.FeatureServiceSourceId, RemoteSourceExecutor.FeatureServiceLayerInput, "passwordSecretReference")]
    [InlineData(RemoteSourceExecutor.FeatureServiceSourceId, RemoteSourceExecutor.FeatureServiceLayerInput, "tokenSecretReference")]
    public async Task RemoteSource_PermittedReference_FailsBeforeReadingAnUnboundOrigin(
        string processId, string selector, string referenceInput)
    {
        var (status, fake) = await RunWithBoundReferenceAsync(
            new SecretSourceCase(processId, selector, referenceInput), "https://example.org");

        status.Should().Be(ExecutionJobStatus.Failed);
        fake.LastRequest.Should().BeNull();
    }

    private sealed record SecretSourceCase(string ProcessId, string Selector, string ReferenceInput);

    private static async Task<(ExecutionJobStatus Status, FakeDagFeatureSource Source)> RunWithBoundReferenceAsync(
        SecretSourceCase source, string serviceOrigin)
    {
        var fake = new FakeDagFeatureSource(source.ProcessId, []);
        var references = ResolverFor("HONUA_TEST_SOURCE_PASSWORD", "resolved-source-password");
        var executor = BuildExecutor(
            fake.SourceId,
            fake,
            services => services.AddSingleton<IRequestSecretReferenceResolver>(references));

        var (status, _, _) = await RunExecutorAsync(
            executor,
            fake.SourceId,
            ("serviceUrl", serviceOrigin + "/service/FeatureServer"),
            (source.Selector, "0"),
            ("username", "reader"),
            (source.ReferenceInput, "env:HONUA_TEST_SOURCE_PASSWORD"));
        return (status, fake);
    }

    [UnitTest]
    public async Task RemoteSource_PasswordSecretReferenceOutsideThePolicy_FailsBeforeReadingTheSource()
    {
        var fake = new FakeDagFeatureSource("source.ogc-features", []);
        var references = ResolverFor("HONUA_TEST_SOURCE_PASSWORD", "resolved-source-password");
        var executor = BuildExecutor(
            fake.SourceId,
            fake,
            services => services.AddSingleton<IRequestSecretReferenceResolver>(references));

        var (status, _, _) = await RunExecutorAsync(
            executor,
            fake.SourceId,
            ("serviceUrl", "https://example.com/ogc"),
            ("collectionId", "buildings"),
            ("username", "reader"),
            ("passwordSecretReference", "env:HONUA_TEST_OTHER_VALUE"));

        status.Should().Be(ExecutionJobStatus.Failed);
        fake.LastRequest.Should().BeNull();
    }

    [UnitTest]
    public async Task RemoteSource_SecretReferenceWithoutRequestReferenceServices_FailsBeforeReadingTheSource()
    {
        var fake = new FakeDagFeatureSource("source.ogc-features", []);

        var (status, _, captured) = await RunAsync(
            fake,
            ("serviceUrl", "https://example.com/ogc"),
            ("collectionId", "buildings"),
            ("username", "reader"),
            ("passwordSecretReference", "env:HONUA_TEST_SOURCE_PASSWORD"));

        status.Should().Be(ExecutionJobStatus.Failed);
        captured.Should().BeNull();
    }

    [UnitTest]
    public async Task RemoteSource_NoRegisteredSource_FailsCleanly()
    {
        // Register a source with a different id so resolution finds no match.
        var fake = new FakeDagFeatureSource("source.wfs", []);
        var executor = BuildExecutor("source.ogc-features", fake);

        var (status, _, _) = await RunExecutorAsync(executor, "source.ogc-features");
        status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    public async Task RemoteSource_SecureConnectionResolverThrows_LogsInnerExceptionAndFailsCleanly()
    {
        // the secure-connection resolution failure is wrapped in a
        // TransformInputException with a sanitized PublicMessage, but the original
        // exception must be preserved as InnerException and logged — not discarded —
        // so an operator can diagnose why the connection could not be resolved.
        var fake = new FakeDagFeatureSource("source.postgis", []);
        var resolver = Substitute.For<Honua.Core.Features.Security.Abstractions.ISecureConnectionResolver>();
        resolver
            .ResolveConnectionStringAsync("broken-connection", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string>(new InvalidOperationException("secret store unreachable")));

        var services = new ServiceCollection();
        services.AddSingleton(fake as IDagFeatureSource);
        services.AddSingleton(resolver);
        var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var options = new GeoprocessingExecutorOptions
        {
            MaxArtifactBytes = 50L * 1024L * 1024L,
            ResultRetention = TimeSpan.FromDays(7)
        };
        var monitor = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        monitor.CurrentValue.Returns(options);

        var logger = new RecordingLogger<RemoteSourceExecutor>();
        var executor = RemoteSourceExecutor.ForProcess("source.postgis", scopeFactory, monitor, logger);

        var (status, _, _) = await RunExecutorAsync(executor, "source.postgis", ("connectionName", "broken-connection"));

        status.Should().Be(ExecutionJobStatus.Failed);
        logger.Entries
            .Any(e => e.Exception is InvalidOperationException { Message: "secret store unreachable" })
            .Should().BeTrue("the original resolver exception must be logged, not discarded");
    }

    [UnitTest]
    public async Task RemoteSource_StreamingBytesExceedMaxArtifactBytes_FailsBeforeFullMaterialization()
    {
        // A feature whose attributes exceed MaxArtifactBytes must fail during streaming,
        // before the full list is materialized and serialized.
        //
        // "overflow-trigger" as an attribute value is ~16 bytes; together with the geometry GeoJSON
        // (~36 bytes), the estimate easily exceeds the 10-byte MaxArtifactBytes ceiling.
        var fake = new FakeDagFeatureSource("source.ogc-features",
        [
            new DagSourceFeature
            {
                GeometryGeoJson = """{"type":"Point","coordinates":[1,2]}""",
                Attributes = new Dictionary<string, object?> { ["name"] = "overflow-trigger" }
            }
        ]);

        var services = new ServiceCollection();
        services.AddSingleton(fake as IDagFeatureSource);
        var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var options = new GeoprocessingExecutorOptions { MaxArtifactBytes = 10 };
        var monitor = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        monitor.CurrentValue.Returns(options);

        var executor = RemoteSourceExecutor.ForProcess(
            "source.ogc-features",
            scopeFactory,
            monitor,
            NullLogger<RemoteSourceExecutor>.Instance);

        var (status, _, _) = await RunExecutorAsync(executor, "source.ogc-features",
            ("serviceUrl", "https://example.com/ogc"),
            ("collectionId", "test-collection"));

        status.Should().Be(ExecutionJobStatus.Failed,
            "the streaming byte-estimate guard must fire before the full feature list is serialized");
        _lastResult!.IsRetryable.Should().BeFalse("the layer is as large on every attempt");
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static JobExecutionResult? _lastResult;

    [UnitTest]
    public async Task RemoteSource_HonuaLayerSelectionRejected_IsTerminalRefusalWithGuidance()
    {
        const string guidance = "the where clause is not supported; use simple comparisons joined by AND";
        var executor = BuildExecutor("source.honua-layer", new RejectingSelectionSource(guidance));

        var (status, uri, _) = await RunExecutorAsync(executor, "source.honua-layer", ("layerId", "7"), ("where", "1=1 AND 'a' = 'a'"));

        status.Should().Be(ExecutionJobStatus.Failed);
        uri.Should().BeNull();
        _lastResult!.ErrorMessage.Should().Be($"Invalid source.honua-layer inputs: {guidance}");
        _lastResult.IsRetryable.Should().BeFalse("a rejected selector fails the same way on every attempt");
    }

    [UnitTest]
    public async Task RemoteSource_MalformedFeatureGeometry_IsTerminalAndSaysWhy()
    {
        var fake = new FakeDagFeatureSource("source.ogc-features",
        [
            new DagSourceFeature
            {
                GeometryGeoJson = """{"type":"LineString","coordinates":[[1,2]]}""",
                Attributes = new Dictionary<string, object?> { ["name"] = "one-point line" }
            }
        ]);

        var (status, uri, _) = await RunAsync(
            fake, ("serviceUrl", "https://example.com/ogc"), ("collectionId", "roads"));

        status.Should().Be(ExecutionJobStatus.Failed);
        uri.Should().BeNull();
        _lastResult!.ErrorMessage.Should().Contain("invalid GeoJSON geometry");
        _lastResult.IsRetryable.Should().BeFalse("the same feature fails on every attempt");
    }

    private sealed class RejectingSelectionSource(string message) : IDagFeatureSource
    {
        public string SourceId => "source.honua-layer";

        public async IAsyncEnumerable<DagSourceFeature> ReadAsync(
            DagSourceRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            throw new DagSourceSelectionException(message);
#pragma warning disable CS0162 // Unreachable: the yield makes this an async iterator.
            yield break;
#pragma warning restore CS0162
        }
    }

    private static RemoteSourceExecutor BuildExecutor(string processId, IDagFeatureSource source, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(source);
        configure?.Invoke(services);
        var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var options = new GeoprocessingExecutorOptions
        {
            MaxArtifactBytes = 50L * 1024L * 1024L,
            ResultRetention = TimeSpan.FromDays(7)
        };
        var monitor = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        monitor.CurrentValue.Returns(options);

        return RemoteSourceExecutor.ForProcess(
            processId,
            scopeFactory,
            monitor,
            NullLogger<RemoteSourceExecutor>.Instance);
    }

    private static async Task<(ExecutionJobStatus Status, string? Uri, DagSourceRequest? Captured)> RunAsync(
        FakeDagFeatureSource source,
        params (string Name, string Value)[] inputs)
    {
        var executor = BuildExecutor(source.SourceId, source);
        var (status, uri, _) = await RunExecutorAsync(executor, source.SourceId, inputs);
        return (status, uri, source.LastRequest);
    }

    private static async Task<(ExecutionJobStatus Status, string? Uri, object? Unused)> RunExecutorAsync(
        RemoteSourceExecutor executor,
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
        _lastResult = result;
        return (result.Status, publishedUri, null);
    }

    private static List<IFeature> ReadFeatures(string dataUri)
    {
        var bytes = Convert.FromBase64String(dataUri[DataUriPrefix.Length..]);
        var json = Encoding.UTF8.GetString(bytes);
        return new GeoJsonReader().Read<FeatureCollection>(json).ToList();
    }

    private static RequestSecretReferenceResolver ResolverFor(string variable, string value)
    {
        var provider = Substitute.For<IConnectionSecretResolver>();
        provider.GetSupportedProviders().Returns(["env"]);
        provider.ResolveSecretAsync($"env:{variable}", Arg.Any<CancellationToken>()).Returns(value);
        return new RequestSecretReferenceResolver(
            provider,
            new RequestSecretReferenceOptions
            {
                AllowedEnvironmentVariables = [variable],
                DestinationBindings = [new() { ReferencePrefix = $"env:{variable}", Destinations = ["https://example.com"] }]
            },
            NullLogger<RequestSecretReferenceResolver>.Instance);
    }

    private sealed class FakeDagFeatureSource : IDagFeatureSource
    {
        private readonly IReadOnlyList<DagSourceFeature> _features;

        public FakeDagFeatureSource(string sourceId, IReadOnlyList<DagSourceFeature> features)
        {
            SourceId = sourceId;
            _features = features;
        }

        public string SourceId { get; }

        public DagSourceRequest? LastRequest { get; private set; }

        public async IAsyncEnumerable<DagSourceFeature> ReadAsync(
            DagSourceRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            foreach (var feature in _features)
            {
                yield return feature;
            }

            await Task.CompletedTask;
        }
    }

    private sealed class RecordingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => NullScope.Instance;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, exception, formatter(state, exception)));
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }
}
