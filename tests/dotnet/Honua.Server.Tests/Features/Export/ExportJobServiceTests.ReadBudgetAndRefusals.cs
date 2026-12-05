// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Io.Export;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using NSubstitute;

namespace Honua.Server.Tests.Features.Export;

public sealed partial class ExportJobServiceTests
{
    [UnitTest]
    [Operation(Operations.Export)]
    public async Task Execute_LayerRead_RunsUnderTheJobBudgetInsteadOfTheServingStatementTimeout()
    {
        var store = Substitute.For<IStreamingFeatureStore>();
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(ExportJobTestData.CreateFeatures());
        var job = ExportJobTestData.CreateJob(Guid.NewGuid().ToString("N"));

        var result = await ExecuteAsync(new ComparingInMemoryProgressStore(), (store, UploadingStorage()), job);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        store.Received(1).StreamFeaturesAsync(
            job.StorageLayerId,
            Arg.Is<FeatureQuery>(query => query.StatementBudget == JobTimeoutPolicy.LongRunning.MaxDuration),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task Execute_ShapefileWithMoreThan255Columns_FailsNamingTheDbfLimit()
    {
        var fields = Enumerable.Range(1, 300)
            .Select(index => new ExportField($"c{index}", ExportFieldType.Integer, true))
            .ToArray();

        var result = await ExecuteShapefileAsync(fields, ExportJobTestData.CreateFeatures());

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
        result.ErrorMessage.Should().Be(
            "Shapefile export cannot write this layer: it has 300 attribute columns and a Shapefile holds at most 255.");
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task Execute_ShapefileWithNumberWiderThanItsDbfField_FailsNamingTheField()
    {
        var result = await ExecuteShapefileAsync(
            [new ExportField("amount", ExportFieldType.Double, true)],
            WideAmount());

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.IsRetryable.Should().BeFalse();
        result.ErrorMessage.Should().StartWith("Shapefile export cannot write this layer: field 'amount'")
            .And.NotContain("1E+25");

        static async IAsyncEnumerable<Feature> WideAmount()
        {
            yield return Feature.Create(1, geometry: null, ImmutableDictionary<string, object?>.Empty.Add("amount", 1e25));
            await Task.CompletedTask;
        }
    }

    private static async Task<JobExecutionResult> ExecuteShapefileAsync(ExportField[] fields, IAsyncEnumerable<Feature> features)
    {
        var store = Substitute.For<IStreamingFeatureStore>();
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(features);
        var job = ExportJobTestData.CreateJob(Guid.NewGuid().ToString("N")) with
        {
            Format = "shapefile",
            GeometryType = ExportGeometryType.Point,
            Fields = fields
        };
        return await ExecuteAsync(new ComparingInMemoryProgressStore(), (store, UploadingStorage()), job);
    }

    private static ICloudFileStorage UploadingStorage()
    {
        var storage = Substitute.For<ICloudFileStorage>();
        storage.UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(ExportJobTestData.Uploaded("export-file", "text/csv"));
        return storage;
    }
}
