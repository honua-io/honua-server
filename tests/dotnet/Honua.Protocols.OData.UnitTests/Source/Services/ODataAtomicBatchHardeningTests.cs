// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OData.UnitTests.Services;

public sealed class ODataAtomicBatchHardeningTests
{
    [UnitTest]
    public async Task AtomicBatch_AliasedLayerIndexAndStorageLayerId_ExecutesInSingleTransaction()
    {
        var writer = new RecordingFeatureWriter(
            FeatureEditResult.Success(1, 1, 0, [7], [EditOperationResult.Success(7)], [EditOperationResult.Success(5)]));
        const string batchJson = """
        {"requests":[
          {"id":"c1","atomicityGroup":"g1","method":"POST","url":"Layers(0)/Features","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"created"}}},
          {"id":"u1","atomicityGroup":"g1","method":"PATCH","url":"Layers(42)/Features(5)","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"updated"}}}
        ]}
        """;

        using var doc = await ExecuteBatchAsync(new AtomicBatchSetup
        { Writer = writer, LayerIndex = 0, StorageLayerId = 42, ExistingId = 5, BatchJson = batchJson });

        doc.RootElement.GetProperty("responses").GetArrayLength().Should().Be(2, doc.RootElement.ToString());
        writer.Calls.Should().ContainSingle(doc.RootElement.ToString());
        writer.Calls[0].LayerId.Should().Be(42);
        writer.Calls[0].Batch.Creates.Should().HaveCount(1);
        writer.Calls[0].Batch.Updates.Should().HaveCount(1);
    }

    [UnitTest]
    public async Task AtomicBatch_DeleteContentIdCreate_StillEnforcesEditGateAndBlocksSiblingCommit()
    {
        var writer = new RecordingFeatureWriter(
            FeatureEditResult.Success(0, 1, 0, updateResults: [EditOperationResult.Success(5)]));
        const string batchJson = """
        {"requests":[
          {"id":"c1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"bad","status":"closed"}}},
          {"id":"d1","atomicityGroup":"g1","method":"DELETE","url":"$c1"},
          {"id":"u1","atomicityGroup":"g1","method":"PATCH","url":"Layers(1)/Features(5)","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"sibling"}}}
        ]}
        """;

        using var doc = await ExecuteBatchAsync(new AtomicBatchSetup
        {
            Writer = writer,
            LayerIndex = 1,
            StorageLayerId = 1,
            ExistingId = 5,
            BatchJson = batchJson,
            Fields = StatusConstraintFields(),
            AttributeRules = StatusOpenInsertRules(),
        });

        writer.Calls.Should().BeEmpty(doc.RootElement.ToString());
        doc.RootElement.ToString().Should().Contain("Status must be open");
    }

    private static MetadataV2Field[] StatusConstraintFields() =>
    [
        new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Editable = true, Nullable = true },
        new MetadataV2Field { Name = "status", Type = MetadataV2FieldType.String, Editable = true, Nullable = true },
    ];

    private static MetadataV2AttributeRule[] StatusOpenInsertRules() =>
    [
        new MetadataV2AttributeRule
        {
            Name = "status-open",
            Type = MetadataV2AttributeRuleType.Constraint,
            ScriptExpression = "$feature.status == 'open'",
            ErrorMessage = "Status must be open.",
            TriggeringEvents = ["insert"],
            IsEnabled = true,
        },
    ];

    [UnitTest]
    public async Task AtomicBatch_PutContentIdCreateMissingRequiredField_IsRejected()
    {
        var writer = new RecordingFeatureWriter(
            FeatureEditResult.Success(1, 0, 0, [7], [EditOperationResult.Success(7)]));
        const string batchJson = """
        {"requests":[
          {"id":"c1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"ok","code":"A1"}}},
          {"id":"p1","atomicityGroup":"g1","method":"PUT","url":"$c1","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"only-name"}}}
        ]}
        """;

        using var doc = await ExecuteBatchAsync(new AtomicBatchSetup
        {
            Writer = writer,
            LayerIndex = 1,
            StorageLayerId = 1,
            ExistingId = 5,
            BatchJson = batchJson,
            Fields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Editable = true, Nullable = false },
                new MetadataV2Field { Name = "code", Type = MetadataV2FieldType.String, Editable = true, Nullable = false },
            ],
        });

        writer.Calls.Should().BeEmpty(doc.RootElement.ToString());
        var payload = doc.RootElement.ToString();
        payload.Should().Contain("\"status\":400").And.Contain("code").And.NotContain("Unknown Content-ID");
    }

    [UnitTest]
    public async Task AtomicBatch_FailedCreateWithContentIdFollowUp_Returns424ForFollowUp()
    {
        var writer = new RecordingFeatureWriter(
            FeatureEditResult.Rollback(createResults: [EditOperationResult.Failure("insert failed")]));
        const string batchJson = """
        {"requests":[
          {"id":"c1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"ok"}}},
          {"id":"u1","atomicityGroup":"g1","method":"PATCH","url":"$c1","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"updated"}}}
        ]}
        """;

        using var doc = await ExecuteBatchAsync(new AtomicBatchSetup
        { Writer = writer, LayerIndex = 1, StorageLayerId = 1, ExistingId = 5, BatchJson = batchJson });

        var statuses = doc.RootElement.GetProperty("responses").EnumerateArray()
            .ToDictionary(r => r.GetProperty("id").GetString()!, r => r.GetProperty("status").GetInt32());
        statuses.Should().ContainKey("c1").WhoseValue.Should().Be(400);
        statuses.Should().ContainKey("u1").WhoseValue.Should().Be(StatusCodes.Status424FailedDependency);
    }

    [UnitTest]
    public async Task AtomicBatch_RolledBackGroupWithCreatedThenDeletedFeature_DoesNotReport201Or204()
    {
        var writer = new RecordingFeatureWriter(
            FeatureEditResult.Rollback(updateResults: [EditOperationResult.PreconditionFailed(5)]));
        const string batchJson = """
        {"requests":[
          {"id":"c1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"temp"}}},
          {"id":"d1","atomicityGroup":"g1","method":"DELETE","url":"$c1"},
          {"id":"u1","atomicityGroup":"g1","method":"PATCH","url":"Layers(1)/Features(5)","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"conflict"}}}
        ]}
        """;

        using var doc = await ExecuteBatchAsync(new AtomicBatchSetup
        { Writer = writer, LayerIndex = 1, StorageLayerId = 1, ExistingId = 5, BatchJson = batchJson });

        var statuses = doc.RootElement.GetProperty("responses").EnumerateArray()
            .ToDictionary(r => r.GetProperty("id").GetString()!, r => r.GetProperty("status").GetInt32());
        statuses.Values.Should().NotContain(201).And.NotContain(204);
        statuses["c1"].Should().Be(StatusCodes.Status424FailedDependency);
        statuses["d1"].Should().Be(StatusCodes.Status424FailedDependency);
        statuses["u1"].Should().Be(StatusCodes.Status409Conflict);
    }

    [UnitTest]
    public async Task AtomicBatch_Ieee754CompatibleStringEncodedBigInteger_IsParsedAndAccepted()
    {
        var writer = new RecordingFeatureWriter(
            FeatureEditResult.Success(1, 0, 0, [7], [EditOperationResult.Success(7)]));
        const string batchJson = """
        {"requests":[
          {"id":"c1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","headers":{"content-type":"application/json;IEEE754Compatible=true"},"body":{"Attributes":{"name":"ok","big":"9007199254740993"}}}
        ]}
        """;

        using var doc = await ExecuteBatchAsync(new AtomicBatchSetup
        {
            Writer = writer,
            LayerIndex = 1,
            StorageLayerId = 1,
            ExistingId = 5,
            BatchJson = batchJson,
            Fields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Editable = true, Nullable = false },
                new MetadataV2Field { Name = "big", Type = MetadataV2FieldType.BigInteger, Editable = true, Nullable = true }
            ]
        });

        var responses = doc.RootElement.GetProperty("responses");
        responses.GetArrayLength().Should().Be(1, doc.RootElement.ToString());
        responses[0].GetProperty("status").GetInt32().Should().Be(201, doc.RootElement.ToString());
        writer.Calls.Should().ContainSingle();
        writer.Calls[0].Batch.Creates[0].Attributes["big"].Should().Be(9007199254740993L);
    }

    [UnitTest]
    public async Task AtomicBatch_DuplicateRequestIdsInGroup_ReturnsBadRequest()
    {
        var writer = new RecordingFeatureWriter(
            FeatureEditResult.Success(2, 0, 0, [7, 8], [EditOperationResult.Success(7), EditOperationResult.Success(8)]));
        const string batchJson = """
        {"requests":[
          {"id":"dup1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"first"}}},
          {"id":"dup1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"second"}}}
        ]}
        """;

        using var doc = await ExecuteBatchAsync(new AtomicBatchSetup
        { Writer = writer, LayerIndex = 1, StorageLayerId = 1, ExistingId = 5, BatchJson = batchJson });

        writer.Calls.Count.Should().Be(0, doc.RootElement.ToString());
        var responses = doc.RootElement.GetProperty("responses");
        responses.GetArrayLength().Should().Be(2);
        responses[0].GetProperty("status").GetInt32().Should().Be(400);
        responses[1].GetProperty("status").GetInt32().Should().Be(400);
        doc.RootElement.ToString().Should().Contain("InvalidRequest");
    }

    [UnitTest]
    public async Task AtomicBatch_DuplicateRequestIdsBesideAUniqueOne_ReportsTheUniqueOneAsDependent()
    {
        var writer = new RecordingFeatureWriter(
            FeatureEditResult.Success(1, 0, 0, [7], [EditOperationResult.Success(7)]));
        const string batchJson = """
        {"requests":[
          {"id":"dup1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","body":{"Attributes":{"name":"first"}}},
          {"id":"unique","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","body":{"Attributes":{"name":"second"}}},
          {"id":"dup1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","body":{"Attributes":{"name":"third"}}}
        ]}
        """;

        using var doc = await ExecuteBatchAsync(new AtomicBatchSetup
        { Writer = writer, LayerIndex = 1, StorageLayerId = 1, ExistingId = 5, BatchJson = batchJson });

        writer.Calls.Should().BeEmpty();
        doc.RootElement.GetProperty("responses").EnumerateArray()
            .Select(static response => response.GetProperty("status").GetInt32()).Should().Equal(400, 424, 400);
    }

    [UnitTest]
    public async Task Batch_RequestReusingAnIdOfAnEarlierAtomicGroup_IsRefusedBeforeItsWrite()
    {
        var writer = new RecordingFeatureWriter(
            FeatureEditResult.Success(1, 0, 0, [7], [EditOperationResult.Success(7)]));
        const string batchJson = """
        {"requests":[
          {"id":"1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"first"}}},
          {"id":"1","method":"DELETE","url":"Layers(1)/Features(5)"}
        ]}
        """;

        using var doc = await ExecuteBatchAsync(new AtomicBatchSetup
        { Writer = writer, LayerIndex = 1, StorageLayerId = 1, ExistingId = 5, BatchJson = batchJson });

        writer.Calls.Should().ContainSingle();
        doc.RootElement.GetProperty("responses").EnumerateArray()
            .Select(static response => response.GetProperty("status").GetInt32()).Should().Equal(201, 400);
    }

    [UnitTest]
    public async Task AtomicBatch_PostToEntityUrl_ReturnsMethodNotAllowed()
    {
        var writer = new RecordingFeatureWriter(
            FeatureEditResult.Success(1, 0, 0, [7], [EditOperationResult.Success(7)]));
        const string batchJson = """
        {"requests":[
          {"id":"p1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features(5)","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"bad"}}}
        ]}
        """;

        using var doc = await ExecuteBatchAsync(new AtomicBatchSetup
        { Writer = writer, LayerIndex = 1, StorageLayerId = 1, ExistingId = 5, BatchJson = batchJson });

        writer.Calls.Count.Should().Be(0, doc.RootElement.ToString());
        var response = doc.RootElement.GetProperty("responses")[0];
        response.GetProperty("status").GetInt32().Should().Be(405);
        response.GetProperty("body").GetProperty("error").GetProperty("code").GetString().Should().Be("MethodNotAllowed");
    }

    [UnitTest]
    public async Task AtomicBatch_PrepareDatabaseFailure_ReturnsInternalServerErrorWithoutLeakingDetails()
    {
        var writer = new RecordingFeatureWriter(
            FeatureEditResult.Success(0, 1, 0, updateResults: [EditOperationResult.Success(5)]));
        const string batchJson = """
        {"requests":[
          {"id":"u1","atomicityGroup":"g1","method":"PATCH","url":"Layers(1)/Features(5)","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"updated"}}}
        ]}
        """;

        using var doc = await ExecuteBatchAsync(new AtomicBatchSetup
        {
            Writer = writer,
            LayerIndex = 1,
            StorageLayerId = 1,
            ExistingId = 5,
            BatchJson = batchJson,
            PrepareReadException = new InvalidOperationException("pg-socket-reset-secret"),
        });

        writer.Calls.Should().BeEmpty(doc.RootElement.ToString());
        var response = doc.RootElement.GetProperty("responses")[0];
        response.GetProperty("status").GetInt32().Should().Be(500);
        doc.RootElement.ToString().Should().NotContain("pg-socket-reset-secret");
    }

    [UnitTest]
    public async Task AtomicBatch_WriterServerFault_MapsTo500AndRedactsMessage()
    {
        var writer = new RecordingFeatureWriter(
            FeatureEditResult.Success(
                0,
                0,
                0,
                createResults: [EditOperationResult.Failure("NpgsqlException: server closed the connection", errorCode: 1000)],
                wasRolledBack: true));
        const string batchJson = """
        {"requests":[
          {"id":"c1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"created"}}}
        ]}
        """;

        using var doc = await ExecuteBatchAsync(new AtomicBatchSetup
        { Writer = writer, LayerIndex = 1, StorageLayerId = 1, ExistingId = 5, BatchJson = batchJson });

        var response = doc.RootElement.GetProperty("responses")[0];
        response.GetProperty("status").GetInt32().Should().Be(500);
        doc.RootElement.ToString().Should().NotContain("NpgsqlException");
    }

    [UnitTest]
    public async Task AtomicBatch_WriterRowSecurityDenial_MapsTo403()
    {
        var writer = new RecordingFeatureWriter(
            FeatureEditResult.Success(
                0,
                0,
                0,
                createResults: [EditOperationResult.Failure("Row is not owned by caller.", errorCode: EditOperationResult.NotPermittedErrorCode)],
                wasRolledBack: true));
        const string batchJson = """
        {"requests":[
          {"id":"c1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"created"}}}
        ]}
        """;

        using var doc = await ExecuteBatchAsync(new AtomicBatchSetup
        { Writer = writer, LayerIndex = 1, StorageLayerId = 1, ExistingId = 5, BatchJson = batchJson });

        var response = doc.RootElement.GetProperty("responses")[0];
        response.GetProperty("status").GetInt32().Should().Be(403);
    }

    [UnitTest]
    public async Task AtomicBatch_PostCommitReadbackPolicyFailure_ReturnsCommittedAcknowledgementNot500()
    {
        var writer = new RecordingFeatureWriter(
            FeatureEditResult.Success(1, 0, 0, [7], [EditOperationResult.Success(7)]));
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(_ => writer.Calls.Count > 0
                ? Task.FromException<ImmutableArray<string>>(new InvalidOperationException("policy store offline"))
                : Task.FromResult(ImmutableArray<string>.Empty));
        const string batchJson = """
        {"requests":[
          {"id":"c1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","headers":{"content-type":"application/json"},"body":{"Attributes":{"name":"created"}}}
        ]}
        """;

        using var doc = await ExecuteBatchAsync(new AtomicBatchSetup
        {
            Writer = writer,
            LayerIndex = 1,
            StorageLayerId = 1,
            ExistingId = 5,
            BatchJson = batchJson,
            FieldMaskSource = maskSource,
        });

        writer.Calls.Should().ContainSingle();
        var response = doc.RootElement.GetProperty("responses")[0];
        response.GetProperty("status").GetInt32().Should().Be(201, doc.RootElement.ToString());
        response.GetProperty("body").GetProperty("ObjectId").GetInt64().Should().Be(7);
    }

    private sealed class AtomicBatchSetup
    {
        public required RecordingFeatureWriter Writer { get; init; }
        public required int LayerIndex { get; init; }
        public required int StorageLayerId { get; init; }
        public required long ExistingId { get; init; }
        public required string BatchJson { get; init; }
        public IReadOnlyList<MetadataV2Field>? Fields { get; init; }
        public IReadOnlyList<MetadataV2AttributeRule>? AttributeRules { get; init; }
        public Exception? PrepareReadException { get; init; }
        public IFieldMaskSource? FieldMaskSource { get; init; }
    }

    private static MetadataV2Graph BuildBatchGraph(AtomicBatchSetup setup)
    {
        var fields = setup.Fields
            ?? [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Editable = true, Nullable = true }];
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-1", "cities", MetadataV2ObjectType.FeatureDataset, fields: fields, accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-1", "res-1", "honua.features", storageLayerId: setup.StorageLayerId)
            .AddService("svc-1", "test", protocols: [ServiceProtocols.OData], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-1", "svc-1", "res-1", layerIndex: setup.LayerIndex,
                serviceLocalId: setup.LayerIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                storageBindingId: "bind-1", isPrimary: true, publicationType: MetadataV2LayerType.ODataEntitySet)
            .Build();
        return setup.AttributeRules is { Count: > 0 }
            ? graph with { Resources = [.. graph.Resources.Select(r => r with { AttributeRules = [.. setup.AttributeRules] })] }
            : graph;
    }

    private static IFeatureReader CreateBatchReader(AtomicBatchSetup setup)
    {
        var existingFeature = Feature.Create(setup.ExistingId, null, ImmutableDictionary<string, object?>.Empty.Add("name", "existing"));
        var reader = Substitute.For<IFeatureReader, IManagedFeatureWriteSupport>();
        ((IManagedFeatureWriteSupport)reader).SupportsManagedWritesAsync(default, default).ReturnsForAnyArgs(true);
        if (setup.PrepareReadException is { } ex)
        {
            reader.GetAsync(setup.StorageLayerId, setup.ExistingId, Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromException<Feature?>(ex));
            reader.QueryAsync(setup.StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromException<QueryResult<Feature>>(ex));
        }
        else
        {
            reader.GetAsync(setup.StorageLayerId, setup.ExistingId, Arg.Any<CancellationToken>()).Returns(existingFeature);
            reader.QueryAsync(setup.StorageLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
                .Returns(QueryResult<Feature>.Create(1, [existingFeature]));
        }
        reader.GetAsync(setup.StorageLayerId, 7, Arg.Any<CancellationToken>())
            .Returns(Feature.Create(7, null, ImmutableDictionary<string, object?>.Empty.Add("name", "created")));
        return reader;
    }

    private static async Task<JsonDocument> ExecuteBatchAsync(AtomicBatchSetup setup)
    {
        var reader = CreateBatchReader(setup);
        await using var sp = BuildServiceProvider(new TestMetadataV2GraphProvider(BuildBatchGraph(setup)), reader, setup);
        var ctx = new DefaultHttpContext
        {
            RequestServices = sp,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice"), new Claim(ClaimTypes.Role, "admin")], "Test"))
        };
        ctx.Request.Method = HttpMethods.Post;
        ctx.Request.Path = "/odata/$batch";
        ctx.Request.ContentType = "application/json";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(setup.BatchJson));
        ctx.Response.Body = new MemoryStream();

        var handler = AuditFixODataBatch4Tests.CreateBatchHandler(reader, setup.Writer);
        var result = await handler.HandleBatchRequestAsync(ctx, CancellationToken.None);
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(ctx.Response.Body);
    }

    private static ServiceProvider BuildServiceProvider(
        IMetadataV2GraphProvider graphProvider,
        IFeatureReader reader,
        AtomicBatchSetup setup)
    {
        var writer = setup.Writer;
        var fieldMaskSource = setup.FieldMaskSource;
        var postgisProvider = Substitute.For<IFeatureDataProvider>();
        postgisProvider.ProviderName.Returns(DataProviderNames.Postgis);
        postgisProvider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        postgisProvider.Reader.Returns(reader);
        postgisProvider.Writer.Returns(writer);
        var router = new FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(),
            new FeatureDataProviderRegistry([postgisProvider]));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddValidationServices();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(new ODataFeatureProviderResolver(reader, writer, router));
        services.AddSingleton(Options.Create(new ODataOptions()));
        services.AddSingleton(Options.Create(new RbacOptions()));
        services.AddSingleton(Options.Create(new LimitsOptions()));
        if (fieldMaskSource is not null)
        {
            services.AddSingleton(fieldMaskSource);
        }
        return services.BuildServiceProvider();
    }

    private sealed class RecordingFeatureWriter(FeatureEditResult result) : IFeatureWriter
    {
        public List<(int LayerId, FeatureEditBatch Batch)> Calls { get; } = [];

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            Calls.Add((layerId, editBatch));
            return Task.FromResult(result);
        }
    }
}
