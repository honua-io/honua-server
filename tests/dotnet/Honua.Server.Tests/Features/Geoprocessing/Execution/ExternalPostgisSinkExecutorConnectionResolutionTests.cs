// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class ExternalPostgisSinkExecutorConnectionResolutionTests
{
    private const string DataUriPrefix = "data:application/geo+json;base64,";

    [Fact]
    public async Task ExecuteAsync_WhenResolverThrows_LogsFailureAndReturnsSanitizedError()
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver
            .ResolveConnectionStringAsync("external-target", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string>(new InvalidOperationException("secret store unreachable")));
        var logger = new RecordingLogger<ExternalPostgisSinkExecutor>();
        var executor = new ExternalPostgisSinkExecutor(Options(), resolver, logger);

        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var input = BuildInputUri(
            new Feature(factory.CreatePoint(new Coordinate(13.405, 52.52)), new AttributesTable { { "name", "berlin" } }));

        var record = Record(
            ("input", input),
            ("connectionName", "external-target"),
            ("schema", "public"),
            ("table", "external_out"),
            ("targetSrid", "4326"));

        var result = await executor.ExecuteAsync(record, Substitute.For<IJobExecutionContext>(), CancellationToken.None);

        Assert.Equal(ExecutionJobStatus.Failed, result.Status);
        Assert.Contains("secure connection could not be resolved", result.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("secret store unreachable", result.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains(logger.Entries, e => e.Exception is InvalidOperationException { Message: "secret store unreachable" });
    }

    [UnitTheory]
    [Operation(Operations.ProcessExecution)]
    [InlineData("honua")]
    [InlineData("honua_raster")]
    public async Task ExecuteAsync_ReservedTargetSchema_RefusesAsInvalidInput(string schema)
    {
        var executor = new ExternalPostgisSinkExecutor(Options(), Substitute.For<ISecureConnectionResolver>());

        var result = await executor.ExecuteAsync(
            TargetRecord(schema, "external_out"), Substitute.For<IJobExecutionContext>(), CancellationToken.None);

        Assert.False(result.IsRetryable);
        Assert.Contains("reserved", result.ErrorMessage, StringComparison.Ordinal);
    }

    private static ExecutionJobRecord TargetRecord(string schema, string table)
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        return Record(
            ("input", BuildInputUri(new Feature(factory.CreatePoint(new Coordinate(1, 2)), new AttributesTable()))),
            ("connectionName", "external-target"),
            ("schema", schema),
            ("table", table),
            ("targetSrid", "4326"));
    }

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

    private static string BuildInputUri(params IFeature[] features)
    {
        var collection = new FeatureCollection();
        foreach (var feature in features)
        {
            collection.Add(feature);
        }

        var json = new GeoJsonWriter().Write(collection);
        return DataUriPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    private static ExecutionJobRecord Record(params (string Name, string Value)[] inputs)
    {
        const string processId = ExternalPostgisSinkExecutor.HandledProcessId;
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

        return new ExecutionJobRecord
        {
            OperationId = "op-ext",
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
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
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
