// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OData.UnitTests.Services;

public sealed class ODataOutboxScopeStorageLayerTests
{
    private const int AliasedPublicLayerId = 99;
    private const int TargetStorageLayerId = 10;
    private const string TargetServiceName = "target-odata-svc";

    [UnitTest]
    public async Task BatchAtomicCreate_AliasedLayer_ResolvesOutboxFromStorageLayerId()
    {
        var writer = new CapturingOutboxWriter();
        var reader = CreateReader();
        var handler = new ODataBatchOperationHandler(
            CreateBatchDependencies(reader, writer),
            NullLogger<ODataBatchOperationHandler>.Instance);
        var context = CreateHttpContext(reader, writer);
        context.Request.Method = "POST";
        context.Request.Path = "/odata/$batch";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""
        {
          "requests": [
            {
              "id": "1",
              "atomicityGroup": "g1",
              "method": "POST",
              "url": "Layers(99)/Features",
              "headers": { "content-type": "application/json" },
              "body": { "name": "created" }
            }
          ]
        }
        """));

        var result = await handler.HandleBatchRequestAsync(context);
        await result.ExecuteAsync(context);

        writer.CapturedLayerId.Should().Be(TargetStorageLayerId);
        writer.CapturedEntry.Should().NotBeNull();
        writer.CapturedEntry!.ServiceId.Should().Be(TargetServiceName);
        writer.CapturedEntry.LayerId.Should().Be(TargetStorageLayerId);
    }

    [UnitTest]
    public async Task CrudCreate_AliasedLayer_ResolvesOutboxFromStorageLayerId()
    {
        var writer = new CapturingOutboxWriter();
        var reader = CreateReader();
        var handler = CreateCrudHandler(reader, writer);
        var context = CreateHttpContext(reader, writer);
        context.Request.Method = "POST";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"name\":\"created\"}"));

        var result = await handler.HandleCreateFeatureAsync(context, AliasedPublicLayerId);
        await result.ExecuteAsync(context);

        writer.CapturedLayerId.Should().Be(TargetStorageLayerId);
        writer.CapturedEntry.Should().NotBeNull();
        writer.CapturedEntry!.ServiceId.Should().Be(TargetServiceName);
        writer.CapturedEntry.LayerId.Should().Be(TargetStorageLayerId);
    }

    [UnitTest]
    public async Task CrudUpdate_AliasedLayer_ResolvesOutboxFromStorageLayerId()
    {
        var writer = new CapturingOutboxWriter();
        var reader = CreateReader();
        var handler = CreateCrudHandler(reader, writer);
        var context = CreateHttpContext(reader, writer);
        context.Request.Method = "PATCH";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"name\":\"updated\"}"));

        var result = await handler.HandleUpdateFeatureAsync(context, AliasedPublicLayerId, objectId: 1);
        await result.ExecuteAsync(context);

        writer.CapturedLayerId.Should().Be(TargetStorageLayerId);
        writer.CapturedEntry.Should().NotBeNull();
        writer.CapturedEntry!.ServiceId.Should().Be(TargetServiceName);
        writer.CapturedEntry.LayerId.Should().Be(TargetStorageLayerId);
    }

    [UnitTest]
    public async Task CrudDelete_AliasedLayer_ResolvesOutboxFromStorageLayerId()
    {
        var writer = new CapturingOutboxWriter();
        var reader = CreateReader();
        var handler = CreateCrudHandler(reader, writer);
        var context = CreateHttpContext(reader, writer);
        context.Request.Method = "DELETE";

        var result = await handler.HandleDeleteFeatureAsync(context, AliasedPublicLayerId, objectId: 1);
        await result.ExecuteAsync(context);

        writer.CapturedLayerId.Should().Be(TargetStorageLayerId);
        writer.CapturedEntry.Should().NotBeNull();
        writer.CapturedEntry!.ServiceId.Should().Be(TargetServiceName);
        writer.CapturedEntry.LayerId.Should().Be(TargetStorageLayerId);
    }

    private static ODataCrudHandler CreateCrudHandler(IFeatureReader reader, IFeatureWriter writer)
    {
        var validator = Substitute.For<IResourceValidator>();
        var validationService = new ODataValidationService(
            new CommonQueryValidator(Options.Create(new LimitsOptions())),
            Options.Create(new ODataOptions()));
        var etagService = new ETagService();
        var dependencies = new ODataCrudDependencies(
            validator,
            reader,
            writer,
            Substitute.For<IGeometryService>(),
            Substitute.For<ICrsRegistry>(),
            etagService,
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            new ODataEditParameterAdapter(NullLogger<ODataEditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance));
        var crudService = new ODataCrudService(dependencies, NullLogger<ODataCrudLog>.Instance);
        var events = new FeatureMutationEventService(
            Substitute.For<IFeatureChangeEventPublisher>(),
            outboxCapabilityProvider: writer as IOutboxCapabilityProvider);
        return new ODataCrudHandler(crudService, validationService, etagService, events);
    }

    private static ODataBatchDependencies CreateBatchDependencies(IFeatureReader reader, IFeatureWriter writer) =>
        new(
            reader,
            writer,
            Substitute.For<IGeometryService>(),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            Substitute.For<ICrsRegistry>(),
            new EditLimits(),
            new ODataValidationService(
                new CommonQueryValidator(Options.Create(new LimitsOptions())),
                Options.Create(new ODataOptions())),
            new ETagService(),
            new ODataEditParameterAdapter(NullLogger<ODataEditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance),
            new FeatureMutationEventService(
                Substitute.For<IFeatureChangeEventPublisher>(),
                outboxCapabilityProvider: writer as IOutboxCapabilityProvider));

    private static IFeatureReader CreateReader()
    {
        var reader = Substitute.For<IFeatureReader, IManagedFeatureWriteSupport>();
        ((IManagedFeatureWriteSupport)reader).SupportsManagedWritesAsync(TargetStorageLayerId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(true));
        var existing = Feature.Create(
            id: 1,
            geometry: null,
            attributes: ImmutableDictionary<string, object?>.Empty.Add("name", "initial"));
        reader.GetAsync(TargetStorageLayerId, 1, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<Feature?>(existing));
        return reader;
    }

    private static DefaultHttpContext CreateHttpContext(IFeatureReader reader, IFeatureWriter writer)
    {
        var graphProvider = BuildAliasedAndDecoyGraph();
        var resolver = CreateResolver(reader, writer);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddValidationServices();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(resolver);
        services.AddSingleton(Options.Create(new ODataOptions()));
        services.AddSingleton(Options.Create(new RbacOptions()));
        services.AddSingleton(Options.Create(new LimitsOptions()));
        var provider = services.BuildServiceProvider();
        var context = new DefaultHttpContext
        {
            RequestServices = provider,
            User = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice"), new Claim(ClaimTypes.Role, "admin")], "test"))
        };
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static TestMetadataV2GraphProvider BuildAliasedAndDecoyGraph()
    {
        MetadataV2Field[] fields =
        [
            new() { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
            new() { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true }
        ];
        var options = new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["primaryKeyColumn"] = System.Text.Json.JsonSerializer.SerializeToElement("objectid"),
            ["attributesColumn"] = System.Text.Json.JsonSerializer.SerializeToElement("attributes"),
            ["layerDiscriminatorColumn"] = System.Text.Json.JsonSerializer.SerializeToElement("layer_id")
        };
        var publicPolicy = new AccessPolicy { AllowAnonymous = true };
        return new TestMetadataV2GraphBuilder()
            .AddResource("res-target", "target", MetadataV2ObjectType.FeatureDataset, fields: fields, accessPolicy: publicPolicy)
            .AddStorageBinding("bind-target", "res-target", "honua.features", storageLayerId: TargetStorageLayerId, options: options)
            .AddService("svc-target", TargetServiceName, protocols: [ServiceProtocols.OData], accessPolicy: publicPolicy)
            .AddPublication("pub-target", "svc-target", "res-target", layerIndex: AliasedPublicLayerId, serviceLocalId: $"{AliasedPublicLayerId}", storageBindingId: "bind-target", publicationType: MetadataV2LayerType.ODataEntitySet)
            .BuildProvider();
    }

    private static ODataFeatureProviderResolver CreateResolver(IFeatureReader reader, IFeatureWriter writer)
    {
        var dataProvider = Substitute.For<IFeatureDataProvider>();
        dataProvider.ProviderName.Returns(DataProviderNames.Postgis);
        dataProvider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        dataProvider.Reader.Returns(reader);
        dataProvider.Writer.Returns(writer);
        var router = new FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(),
            new FeatureDataProviderRegistry([dataProvider]));
        return new ODataFeatureProviderResolver(reader, writer, router);
    }

    private sealed class CapturingOutboxWriter : IFeatureWriter, IOutboxCapabilityProvider
    {
        public bool SupportsTransactionalOutbox => true;

        public string? CapabilityLimitationDescription => null;

        public int? CapturedLayerId { get; private set; }

        public FeatureChangeOutboxEntry? CapturedEntry { get; private set; }

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            CapturedLayerId = layerId;
            var scope = FeatureMutationOutboxScope.Current;
            var operation = !editBatch.Creates.IsDefaultOrEmpty
                ? "create"
                : !editBatch.Updates.IsDefaultOrEmpty
                    ? "update"
                    : "delete";
            CapturedEntry = scope?.EntryFactory(1, operation, null);
            return Task.FromResult(new FeatureEditResult
            {
                CreatedCount = editBatch.Creates.IsDefault ? 0 : editBatch.Creates.Length,
                UpdatedCount = editBatch.Updates.IsDefault ? 0 : editBatch.Updates.Length,
                DeletedCount = editBatch.Deletes.IsDefault ? 0 : editBatch.Deletes.Length,
                CreateResults = editBatch.Creates.IsDefaultOrEmpty ? [] : [EditOperationResult.Success(1)],
                UpdateResults = editBatch.Updates.IsDefaultOrEmpty ? [] : [EditOperationResult.Success(1)],
                DeleteResults = editBatch.Deletes.IsDefaultOrEmpty ? [] : [EditOperationResult.Success(1)]
            });
        }
    }
}
