// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;
using static Honua.Protocols.OData.Tests.Services.ODataCrudServiceFixture;

namespace Honua.Protocols.OData.Tests.Services;

[Trait("Category", "Unit")]
[Trait("Component", "OData")]
[Trait("Feature", "Crud")]
public sealed class ODataCrudServiceWriteAcknowledgementTests
{
    private const string RowSecurityMessage = "Edit not permitted: the feature would fall outside the row-level security scope of the caller.";

    [UnitTheory]
    [InlineData(EditOperationResult.NotPermittedErrorCode, 403)]
    [InlineData(FeatureEditGate.RejectedErrorCode, 400)]
    [InlineData(1000, 500)]
    public async Task UpdateFeatureAsync_WhenTheWriterFailsTheRow_ReturnsTheRowError(int rowErrorCode, int expectedStatus)
    {
        var writer = new StubFeatureWriter(FeatureEditResult.Success(0, 0, 0,
            updateResults: [EditOperationResult.Failure(RowSecurityMessage, rowErrorCode, ObjectId)]));

        var result = await UpdateStoredRowAsync(writer, CreateNamedResource(), new Dictionary<string, object?> { ["name"] = "south" });

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(expectedStatus);
        result.MutationFeature.Should().BeNull();
    }

    [UnitTest]
    public async Task UpdateFeatureAsync_WhenTheCommitOutcomeIsUnknown_ReturnsServerError()
    {
        var writer = new StubFeatureWriter(FeatureEditResult.Success(0, 0, 0,
            updateResults: [EditOperationResult.FailureWithUnknownCommitOutcome("Update failed.", objectId: ObjectId)]));

        var result = await UpdateStoredRowAsync(writer, CreateNamedResource(), new Dictionary<string, object?> { ["name"] = "south" });

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(500);
        result.ErrorMessage.Should().NotContain("Update failed.", "server failures keep the generic message");
    }

    [UnitTest]
    public Task UpdateFeatureAsync_WhenTheCommittedRowIsNotFoundOnReadBack_AcknowledgesTheUpdate()
        => AssertUpdateAcknowledgedWhenReadBackFailsAsync(static () => Task.FromResult<Feature?>(null));

    [UnitTest]
    public Task UpdateFeatureAsync_WhenTheCommittedRowReadBackThrows_AcknowledgesTheUpdate()
        => AssertUpdateAcknowledgedWhenReadBackFailsAsync(static () => throw new OperationCanceledException());

    [UnitTest]
    public async Task UpdateFeatureAsync_WhenCommittedRowReadBackFails_LogsWarningAndAcknowledgesUpdate()
    {
        var writer = SucceedingUpdateWriter();
        var stored = Feature.Create(ObjectId, null, ImmutableDictionary<string, object?>.Empty.Add("name", "north"));
        var failure = new InvalidOperationException("post-commit readback query failed");
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(Arg.Any<int>(), ObjectId, Arg.Any<CancellationToken>())
            .Returns(_ => writer.AppliedBatch is null ? Task.FromResult<Feature?>(stored) : Task.FromException<Feature?>(failure));
        var logger = Substitute.For<ILogger<ODataCrudLog>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var service = CreateCommittedServiceWithLogger(reader, writer, logger);

        var result = await service.UpdateFeatureAsync(
            new ODataUpdateRequest(LayerId, ObjectId, Payload(new Dictionary<string, object?> { ["name"] = "south" }),
                "https://example.test", null, null, LayerId, false, CreateNamedResource(), reader), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.StatusCode.Should().Be(200);
        logger.Received(1).Log(
            LogLevel.Warning,
            Arg.Is<EventId>(id => id.Id == 7634),
            Arg.Any<object>(),
            failure,
            Arg.Any<Func<object, Exception?, string>>());
    }

    [UnitTest]
    public async Task DeleteFeatureAsync_WhenRowSecurityRejectsTheRow_ReturnsForbidden()
    {
        var reader = ReaderWithStoredRow(new Dictionary<string, object?>());
        var service = CreateCommittedService(reader, new StubFeatureWriter(FeatureEditResult.Success(0, 0, 0,
            deleteResults: [EditOperationResult.Failure(RowSecurityMessage, EditOperationResult.NotPermittedErrorCode, ObjectId)])));

        var result = await service.DeleteFeatureAsync(
            new ODataDeleteRequest(LayerId, ObjectId, null, null, LayerId, CreateNamedResource(), reader), CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(403);
    }

    [UnitTest]
    public async Task CreateFeatureAsync_WhenRowSecurityRejectsTheRow_ReturnsForbidden()
    {
        var reader = Substitute.For<IFeatureReader>();
        var service = CreateCommittedService(reader, new StubFeatureWriter(FeatureEditResult.Success(0, 0, 0,
            createResults: [EditOperationResult.Failure(RowSecurityMessage, EditOperationResult.NotPermittedErrorCode)])));

        var result = await service.CreateFeatureAsync(
            new ODataCreateRequest(LayerId, Payload(new Dictionary<string, object?> { ["name"] = "south" }), "https://example.test",
                LayerId, CreateNamedResource(), reader), CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(403);
    }

    private static async Task AssertUpdateAcknowledgedWhenReadBackFailsAsync(Func<Task<Feature?>> committedRowReadBack)
    {
        var writer = SucceedingUpdateWriter();
        var stored = Feature.Create(ObjectId, null, ImmutableDictionary<string, object?>.Empty.Add("name", "north"));
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(Arg.Any<int>(), ObjectId, Arg.Any<CancellationToken>())
            .Returns(_ => writer.AppliedBatch is null ? Task.FromResult<Feature?>(stored) : committedRowReadBack());
        var service = CreateCommittedService(reader, writer);

        var result = await service.UpdateFeatureAsync(
            new ODataUpdateRequest(LayerId, ObjectId, Payload(new Dictionary<string, object?> { ["name"] = "south" }),
                "https://example.test", null, null, LayerId, false, CreateNamedResource(), reader), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.StatusCode.Should().Be(200);
        result.ETag.Should().BeNull();
        result.Data.Should().ContainKey("ObjectId").WhoseValue.Should().Be(ObjectId);
    }

    [UnitTest]
    public async Task UpdateFeatureAsync_WhenReadbackIsAcknowledgementOnly_OmitsRowDataAndKeepsMutationFeature()
    {
        var writer = SucceedingUpdateWriter();
        var stored = Feature.Create(ObjectId, null, ImmutableDictionary<string, object?>.Empty.Add("name", "secret-north"));
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(Arg.Any<int>(), ObjectId, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Feature?>(stored));
        var service = CreateCommittedService(reader, writer);

        var result = await service.UpdateFeatureAsync(
            new ODataUpdateRequest(LayerId, ObjectId, Payload(new Dictionary<string, object?> { ["name"] = "secret-south" }),
                "https://example.test", null, null, LayerId, false, CreateNamedResource(), reader)
            {
                ReadbackMode = ODataReadbackMode.AcknowledgementOnly
            },
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.ETag.Should().BeNull();
        result.Data!.Keys.Should().BeEquivalentTo("LayerId", "ObjectId");
        result.MutationFeature.Should().NotBeNull();
    }
}
