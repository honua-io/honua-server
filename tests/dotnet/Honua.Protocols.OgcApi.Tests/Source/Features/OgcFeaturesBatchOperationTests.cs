// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Events;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.ServiceDefaults;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Protocol(TestProtocols.OgcApiFeatures)]
[Collection("Database")]
public sealed class OgcFeaturesBatchOperationTests : IClassFixture<OgcFeaturesBatchOperationTestsFixture>
{
    private readonly WebAppFixture _fixture;
    private const int TestLayerId = 0;

    public OgcFeaturesBatchOperationTests(OgcFeaturesBatchOperationTestsFixture fixture)
    {
        _fixture = fixture.App;
    }

    [IntegrationTest]
    [Operation(Operations.BulkCreate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_WithUnsupportedContentType_ReturnsUnsupportedMediaType()
    {
        using var requestContent = new StringContent("""{"operations":[]}""", Encoding.UTF8, "text/plain");
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items/batch",
            requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [IntegrationTest]
    [Operation(Operations.BulkCreate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_WithNullOperations_ReturnsBadRequest()
    {
        using var requestContent = new StringContent("""{"operations":null}""", Encoding.UTF8, MediaTypes.Json);
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items/batch",
            requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.BulkCreate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_WithNullOperationType_ReturnsUnprocessableEntityWithPerOperationBadRequest()
    {
        using var requestContent = new StringContent("""{"operations":[{"id":"missing-type","type":null}]}""", Encoding.UTF8, MediaTypes.Json);
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items/batch",
            requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var responseContent = await response.Content.ReadAsStringAsync();
        var batchResponse = JsonSerializer.Deserialize(responseContent, OgcJsonContext.Default.BatchOperationResponse);

        batchResponse.Should().NotBeNull();
        batchResponse!.HasErrors.Should().BeTrue();
        batchResponse.Results.Should().ContainSingle();
        batchResponse.Results[0].OperationId.Should().Be("missing-type");
        batchResponse.Results[0].StatusCode.Should().Be(400);
    }

    [IntegrationTest]
    [Operation(Operations.BulkCreate, Operations.BulkUpdate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_WithCreateAndUpdate_ReturnsSuccess()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Batch Original");

        var batchRequest = new BatchRequest
        {
            Operations =
            [
                new BatchOperation
                {
                    Id = "create-1",
                    Type = "CREATE",
                    Feature = CreatePointFeature("Batch Created", "[-122.4194, 37.7749]")
                },
                new BatchOperation
                {
                    Id = "update-1",
                    Type = "UPDATE",
                    FeatureId = existingId.ToString(CultureInfo.InvariantCulture),
                    Feature = CreatePointFeature("Batch Updated", "[-122.5, 37.8]")
                }
            ]
        };

        var json = JsonSerializer.Serialize(batchRequest, OgcJsonContext.Default.BatchRequest);
        using var requestContent = new StringContent(json, Encoding.UTF8, MediaTypes.Json);
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items/batch",
            requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseContent = await response.Content.ReadAsStringAsync();
        var batchResponse = JsonSerializer.Deserialize(responseContent, OgcJsonContext.Default.BatchOperationResponse);

        batchResponse.Should().NotBeNull();
        batchResponse!.HasErrors.Should().BeFalse();
        batchResponse.ProcessedCount.Should().Be(2);
        batchResponse.SuccessCount.Should().Be(2);
        batchResponse.Results.Should().HaveCount(2);

        var createResult = batchResponse.Results.Single(result => result.OperationId == "create-1");
        createResult.IsSuccess.Should().BeTrue();
        createResult.StatusCode.Should().Be(201);
        createResult.FeatureId.Should().NotBeNullOrWhiteSpace();

        var updateResult = batchResponse.Results.Single(result => result.OperationId == "update-1");
        updateResult.IsSuccess.Should().BeTrue();
        updateResult.StatusCode.Should().Be(200);
        updateResult.FeatureId.Should().Be(existingId.ToString(CultureInfo.InvariantCulture));
    }

    [IntegrationTest]
    [Operation(Operations.BulkCreate, Operations.BulkUpdate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_WithUpdateOfMissingFeature_ReturnsConflictAndSavesNothing()
    {
        var initialCount = await CountFeaturesAsync();

        var batchRequest = new BatchRequest
        {
            Operations =
            [
                new BatchOperation
                {
                    Id = "bad-update",
                    Type = "UPDATE",
                    FeatureId = "9999999",
                    Feature = CreatePointFeature("Missing Feature", "[-122.3, 37.7]")
                },
                new BatchOperation
                {
                    Id = "good-create",
                    Type = "CREATE",
                    Feature = CreatePointFeature("Partial Success", "[-122.6, 37.8]")
                }
            ]
        };

        var json = JsonSerializer.Serialize(batchRequest, OgcJsonContext.Default.BatchRequest);
        using var requestContent = new StringContent(json, Encoding.UTF8, MediaTypes.Json);
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items/batch",
            requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var responseContent = await response.Content.ReadAsStringAsync();
        var batchResponse = JsonSerializer.Deserialize(responseContent, OgcJsonContext.Default.BatchOperationResponse);

        batchResponse.Should().NotBeNull();
        batchResponse!.HasErrors.Should().BeTrue();
        batchResponse.ProcessedCount.Should().Be(2);
        batchResponse.SuccessCount.Should().Be(0);
        batchResponse.Results.Should().HaveCount(2);

        var errorResult = batchResponse.Results.Single(result => result.OperationId == "bad-update");
        errorResult.IsSuccess.Should().BeFalse();
        errorResult.StatusCode.Should().Be(404);

        var rolledBackResult = batchResponse.Results.Single(result => result.OperationId == "good-create");
        rolledBackResult.IsSuccess.Should().BeFalse();
        rolledBackResult.StatusCode.Should().Be(424);
        rolledBackResult.ErrorMessage.Should().Be("Operation rolled back.");

        var finalCount = await CountFeaturesAsync();
        finalCount.Should().Be(initialCount);
    }

    [IntegrationTest]
    [Operation(Operations.BulkCreate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_WithValidCreateAndInvalidOperation_ReturnsUnprocessableEntityAndSavesNothing()
    {
        var initialCount = await CountFeaturesAsync();

        var batchRequest = new BatchRequest
        {
            Operations =
            [
                new BatchOperation
                {
                    Id = "valid-create",
                    Type = "CREATE",
                    Feature = CreatePointFeature("Must Not Persist", "[-122.2, 37.5]")
                },
                new BatchOperation { Id = "invalid-op", Type = "UPSERT" }
            ]
        };

        var json = JsonSerializer.Serialize(batchRequest, OgcJsonContext.Default.BatchRequest);
        using var requestContent = new StringContent(json, Encoding.UTF8, MediaTypes.Json);
        var response = await _fixture.Client.PostAsync($"/ogc/features/collections/{TestLayerId}/items/batch", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var batchResponse = JsonSerializer.Deserialize(
            await response.Content.ReadAsStringAsync(),
            OgcJsonContext.Default.BatchOperationResponse);

        batchResponse.Should().NotBeNull();
        batchResponse!.HasErrors.Should().BeTrue();
        batchResponse.SuccessCount.Should().Be(0);
        batchResponse.Results.Should().Contain(result => result.OperationId == "invalid-op" && result.StatusCode == 400);

        var finalCount = await CountFeaturesAsync();
        finalCount.Should().Be(initialCount);
    }

    [IntegrationTest]
    [Operation(Operations.BulkCreate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_WithFailFast_StopsAfterFirstError()
    {
        var initialCount = await CountFeaturesAsync();

        var batchRequest = new BatchRequest
        {
            FailFast = true,
            Operations =
            [
                new BatchOperation
                {
                    Id = "invalid-op",
                    Type = "UPSERT"
                },
                new BatchOperation
                {
                    Id = "skipped-create",
                    Type = "CREATE",
                    Feature = CreatePointFeature("Skipped", "[-122.1, 37.6]")
                }
            ]
        };

        var json = JsonSerializer.Serialize(batchRequest, OgcJsonContext.Default.BatchRequest);
        using var requestContent = new StringContent(json, Encoding.UTF8, MediaTypes.Json);
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items/batch",
            requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var responseContent = await response.Content.ReadAsStringAsync();
        var batchResponse = JsonSerializer.Deserialize(responseContent, OgcJsonContext.Default.BatchOperationResponse);

        batchResponse.Should().NotBeNull();
        batchResponse!.HasErrors.Should().BeTrue();
        batchResponse.ProcessedCount.Should().Be(1);
        batchResponse.SuccessCount.Should().Be(0);
        batchResponse.Results.Should().ContainSingle();

        var errorResult = batchResponse.Results.Single();
        errorResult.OperationId.Should().Be("invalid-op");
        errorResult.IsSuccess.Should().BeFalse();
        errorResult.StatusCode.Should().Be(400);

        var finalCount = await CountFeaturesAsync();
        finalCount.Should().Be(initialCount);
    }

    [IntegrationTest]
    [Operation(Operations.BulkDelete, Operations.BulkUpdate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_WithDeleteThenUpdate_RollsBackEarlierDelete()
    {
        var featureId = await _fixture.InsertFeatureAsync(TestLayerId, "Delete Then Update");

        var batchRequest = new BatchRequest
        {
            Operations =
            [
                new BatchOperation
                {
                    Id = "delete-first",
                    Type = "DELETE",
                    FeatureId = featureId.ToString(CultureInfo.InvariantCulture)
                },
                new BatchOperation
                {
                    Id = "update-second",
                    Type = "UPDATE",
                    FeatureId = featureId.ToString(CultureInfo.InvariantCulture),
                    Feature = CreatePointFeature("Should Roll Back", "[-122.2, 37.6]")
                }
            ]
        };

        var json = JsonSerializer.Serialize(batchRequest, OgcJsonContext.Default.BatchRequest);
        using var requestContent = new StringContent(json, Encoding.UTF8, MediaTypes.Json);
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items/batch",
            requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var responseContent = await response.Content.ReadAsStringAsync();
        var batchResponse = JsonSerializer.Deserialize(responseContent, OgcJsonContext.Default.BatchOperationResponse);

        batchResponse.Should().NotBeNull();
        batchResponse!.HasErrors.Should().BeTrue();

        var deleteResult = batchResponse.Results.Single(result => result.OperationId == "delete-first");
        deleteResult.IsSuccess.Should().BeFalse();
        deleteResult.StatusCode.Should().Be(424);
        deleteResult.ErrorMessage.Should().Be("Operation rolled back.");

        var updateResult = batchResponse.Results.Single(result => result.OperationId == "update-second");
        updateResult.IsSuccess.Should().BeFalse();
        updateResult.StatusCode.Should().Be(404);

        var featureResponse = await _fixture.Client.GetAsync(
            $"/ogc/features/collections/{TestLayerId}/items/{featureId}");
        featureResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.BulkCreate, Operations.BulkUpdate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_WhenEventPublishFails_ReturnsSuccess()
    {
        await using var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IFeatureChangeEventPublisher>(new ThrowingFeatureChangeEventPublisher());
        await fixture.InitializeAsync();

        var existingId = await fixture.InsertFeatureAsync(TestLayerId, "Batch Original");
        var batchRequest = new BatchRequest
        {
            Operations =
            [
                new BatchOperation
                {
                    Id = "create-1",
                    Type = "CREATE",
                    Feature = CreatePointFeature("Batch Created", "[-122.4194, 37.7749]")
                },
                new BatchOperation
                {
                    Id = "update-1",
                    Type = "UPDATE",
                    FeatureId = existingId.ToString(CultureInfo.InvariantCulture),
                    Feature = CreatePointFeature("Batch Updated", "[-122.5, 37.8]")
                }
            ]
        };

        var json = JsonSerializer.Serialize(batchRequest, OgcJsonContext.Default.BatchRequest);
        using var requestContent = new StringContent(json, Encoding.UTF8, MediaTypes.Json);
        var response = await fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items/batch",
            requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseContent = await response.Content.ReadAsStringAsync();
        var batchResponse = JsonSerializer.Deserialize(responseContent, OgcJsonContext.Default.BatchOperationResponse);

        batchResponse.Should().NotBeNull();
        batchResponse!.HasErrors.Should().BeFalse();
        batchResponse.SuccessCount.Should().Be(2);
    }

    [IntegrationTest]
    [Operation(Operations.BulkCreate, Operations.BulkUpdate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_WithNullPropertiesOnCreateAndUpdate_ReturnsOk()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "Batch Null Properties Original");
        var existingIdText = existingId.ToString(CultureInfo.InvariantCulture);
        var payload = $$$"""
            {"operations":[
              {"id":"create-null-props","type":"CREATE","feature":{"type":"Feature","geometry":{"type":"Point","coordinates":[-122.4194,37.7749]},"properties":null}},
              {"id":"update-null-props","type":"UPDATE","featureId":"{{{existingIdText}}}","feature":{"type":"Feature","geometry":{"type":"Point","coordinates":[-122.5,37.8]},"properties":null}}
            ]}
            """;

        using var requestContent = new StringContent(payload, Encoding.UTF8, MediaTypes.Json);
        var response = await _fixture.Client.PostAsync(
            $"/ogc/features/collections/{TestLayerId}/items/batch",
            requestContent);

        var responseContent = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseContent);

        var batchResponse = JsonSerializer.Deserialize(responseContent, OgcJsonContext.Default.BatchOperationResponse);
        batchResponse.Should().NotBeNull();
        batchResponse!.HasErrors.Should().BeFalse();
        batchResponse.SuccessCount.Should().Be(2);
        batchResponse.Results.Should().Contain(r => r.OperationId == "create-null-props" && r.StatusCode == 201);
        batchResponse.Results.Should().Contain(r => r.OperationId == "update-null-props" && r.StatusCode == 200);
    }

    [IntegrationTest]
    [Operation(Operations.BulkCreate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_CreateOmittingRequiredField_ReturnsUnprocessableEntityWithPerOperationBadRequest()
    {
        await WithRequiredNameFieldAsync(async () =>
        {
            var batchRequest = new BatchRequest
            {
                Operations =
                [
                    new BatchOperation
                    {
                        Id = "missing-name",
                        Type = "CREATE",
                        Feature = CreatePointFeatureWithoutName("[-122.4, 37.7]")
                    }
                ]
            };
            using var content = new StringContent(
                JsonSerializer.Serialize(batchRequest, OgcJsonContext.Default.BatchRequest),
                Encoding.UTF8,
                MediaTypes.Json);
            using var response = await _fixture.Client.PostAsync(
                $"/ogc/features/collections/{TestLayerId}/items/batch",
                content);

            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, body);
            var batchResponse = JsonSerializer.Deserialize(body, OgcJsonContext.Default.BatchOperationResponse);
            batchResponse!.HasErrors.Should().BeTrue();
            batchResponse.Results.Should().ContainSingle();
            batchResponse.Results[0].StatusCode.Should().Be(400);
            batchResponse.Results[0].ErrorMessage.Should().Contain("name");
        });
    }

    [IntegrationTest]
    [Operation(Operations.BulkUpdate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_UpdateOmittingRequiredField_ReturnsUnprocessableEntityAndPreservesStoredValue()
    {
        var existingId = await _fixture.InsertFeatureAsync(TestLayerId, "KeepName");
        await WithRequiredNameFieldAsync(async () =>
        {
            var batchRequest = new BatchRequest
            {
                Operations =
                [
                    new BatchOperation
                    {
                        Id = "update-missing-name",
                        Type = "UPDATE",
                        FeatureId = existingId.ToString(CultureInfo.InvariantCulture),
                        Feature = CreatePointFeatureWithoutName("[-122.4, 37.7]")
                    }
                ]
            };
            using var content = new StringContent(
                JsonSerializer.Serialize(batchRequest, OgcJsonContext.Default.BatchRequest),
                Encoding.UTF8,
                MediaTypes.Json);
            using var response = await _fixture.Client.PostAsync(
                $"/ogc/features/collections/{TestLayerId}/items/batch",
                content);

            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, body);
            var batchResponse = JsonSerializer.Deserialize(body, OgcJsonContext.Default.BatchOperationResponse);
            batchResponse!.Results.Should().ContainSingle();
            batchResponse.Results[0].StatusCode.Should().Be(400);
            batchResponse.Results[0].ErrorMessage.Should().Contain("name");
        });

        using var persisted = await _fixture.Client.GetAsync($"/ogc/features/collections/{TestLayerId}/items/{existingId}");
        (await persisted.Content.ReadAsStringAsync()).Should().Contain("KeepName");
    }

    [IntegrationTest]
    [Operation(Operations.BulkCreate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_WhenServerErrorOccurs_RecordsTelemetryErrorAndLogsFailure()
    {
        var writer = Substitute.For<IFeatureWriter>();
        writer.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult(new FeatureEditResult
        {
            CreatedCount = 0,
            UpdatedCount = 0,
            DeletedCount = 0,
            CreateResults = [EditOperationResult.Failure("Database write error.", errorCode: 500)],
            WasRolledBack = true
        }));
        var (logger, loggerProvider) = CreateCapturingLogger();
        await using var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService(writer)
            .ConfigureServices(services => services.AddLogging(builder => builder.AddProvider(loggerProvider)));
        await fixture.InitializeAsync();

        var spans = new ConcurrentBag<Activity>();
        using var listener = StartTelemetryListener(spans);
        var batchRequest = new BatchRequest
        {
            Operations = [new BatchOperation { Id = "op-500", Type = "CREATE", Feature = CreatePointFeature("Fail", "[-122.4, 37.7]") }]
        };
        using var content = new StringContent(JsonSerializer.Serialize(batchRequest, OgcJsonContext.Default.BatchRequest), Encoding.UTF8, MediaTypes.Json);
        using var response = await fixture.Client.PostAsync($"/ogc/features/collections/{TestLayerId}/items/batch", content);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var editSpan = spans.Should().ContainSingle(activity =>
            Equals(activity.GetTagItem(HonuaTelemetry.Tags.Protocol), HonuaTelemetry.Protocols.OgcFeatures) &&
            Equals(activity.GetTagItem(HonuaTelemetry.Tags.Operation), "batch")).Subject;
        editSpan.Status.Should().Be(ActivityStatusCode.Error);
        logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Should().Contain(call =>
                Equals(call.GetArguments()[0], LogLevel.Error) &&
                call.GetArguments()[2]!.ToString()!.Contains($"failed for collection {TestLayerId} with status 500", StringComparison.Ordinal));
    }

    private static (ILogger Logger, ILoggerProvider Provider) CreateCapturingLogger()
    {
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var provider = Substitute.For<ILoggerProvider>();
        provider.CreateLogger(Arg.Any<string>()).Returns(logger);
        return (logger, provider);
    }

    private static ActivityListener StartTelemetryListener(ConcurrentBag<Activity> spans)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == HonuaTelemetry.ActivitySource.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => spans.Add(activity)
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private async Task WithRequiredNameFieldAsync(Func<Task> action)
    {
        _fixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field
        {
            Name = "name",
            Type = MetadataV2FieldType.String,
            Nullable = false,
            Description = "Name"
        });
        try
        {
            await action();
        }
        finally
        {
            _fixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field
            {
                Name = "name",
                Type = MetadataV2FieldType.String,
                Nullable = true,
                Description = "Name"
            });
        }
    }

    private static GeoJsonFeature CreatePointFeatureWithoutName(string coordinatesJson)
        => new()
        {
            Type = "Feature",
            Geometry = new SimpleGeoJsonGeometry { Type = "Point", CoordinatesJson = coordinatesJson },
            Properties = new Dictionary<string, object?> { ["category"] = "city" }
        };

    private static GeoJsonFeature CreatePointFeature(string name, string coordinatesJson)
    {
        return new GeoJsonFeature
        {
            Type = "Feature",
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = coordinatesJson
            },
            Properties = new Dictionary<string, object?>
            {
                ["name"] = name
            }
        };
    }

    private async Task<long> CountFeaturesAsync()
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM features WHERE layer_id = @layerId;";
        command.Parameters.Add(new NpgsqlParameter
        {
            ParameterName = "layerId",
            Value = TestLayerId
        });
        var result = await command.ExecuteScalarAsync();
        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    private sealed class ThrowingFeatureChangeEventPublisher : IFeatureChangeEventPublisher
    {
        public Task PublishAsync(FeatureChangeEventRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("publish failed");

        public Task PublishStrictAsync(FeatureChangeEventRequest request, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("publish failed");
    }

}

public sealed class OgcFeaturesBatchOperationTestsFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}
