// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OgcApi.UnitTests.Features;

public sealed class OgcFeaturesUpdateReadbackAuthTests
{
    private static readonly CrsDefinition Crs84 = new("http://www.opengis.net/def/crs/OGC/1.3/CRS84", 4326, AxisOrder.EastNorth, true);

    [UnitTest]
    public async Task CompleteUpdateAsync_WriteOnlyCaller_ReturnsNoContentAndStillPublishesMutationEvent()
    {
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        var reader = StubReader();
        var (handler, target) = CreateHarness(reader, publisher);
        var context = CreateContext(["write:parks/shirts"], masks: null);
        using var scope = LayerDefinitionFilterScope.Push(target.Validation.Publication);

        var result = await handler.CompleteUpdateAsync(
            target, new OgcFeaturesTransactionHandler.UpdateResponse(context, "shirts", Crs84), CancellationToken.None);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status204NoContent);
        await reader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await publisher.Received(1).PublishAsync(
            Arg.Is<FeatureChangeEventRequest>(e =>
                e.Operation == "update"
                && e.ObjectId == 42
                && e.PropertiesJson != null
                && e.PropertiesJson.Contains("secret", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task CompleteUpdateAsync_ReadWriteCaller_ReturnsGeoJsonWithMaskedFieldHidden()
    {
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        var reader = StubReader();
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret"));
        var (handler, target) = CreateHarness(reader, publisher);
        var context = CreateContext(["read:parks/shirts", "write:parks/shirts"], masks);
        using var scope = LayerDefinitionFilterScope.Push(target.Validation.Publication);

        var result = await handler.CompleteUpdateAsync(
            target, new OgcFeaturesTransactionHandler.UpdateResponse(context, "shirts", Crs84), CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        var props = doc.RootElement.GetProperty("properties");
        props.GetProperty("color").GetString().Should().Be("red");
        props.TryGetProperty("secret", out _).Should().BeFalse();
    }

    private static IFeatureReader StubReader()
    {
        var row = new Feature
        {
            Id = 42,
            Geometry = null,
            Attributes = ImmutableDictionary<string, object?>.Empty
                .Add("objectid", 42L)
                .Add("color", "red")
                .Add("secret", "classified"),
        };
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(7, 42, Arg.Any<CancellationToken>()).Returns(row);
        reader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [row]));
        return reader;
    }

    private static (OgcFeaturesTransactionHandler Handler, OgcFeaturesTransactionHandler.UpdateTarget Target) CreateHarness(
        IFeatureReader reader, IFeatureChangeEventPublisher publisher)
    {
        var geometry = new OgcFeaturesGeometryServices(
            Substitute.For<IGeometryService>(), Substitute.For<ICoordinateTransformService>(), Options.Create(new LimitsOptions()));
        var deps = new OgcFeaturesEditDependencies(
            reader, Substitute.For<IFeatureWriter>(), new WellKnownCrsRegistry(), geometry,
            new OgcFeaturesEditParameterAdapter(NullLogger<OgcFeaturesEditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance), Substitute.For<IQueryProcessor>(), new ETagService(),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()), new FeatureMutationEventService(publisher));
        var handler = new OgcFeaturesTransactionHandler(deps, NullLogger<OgcFeaturesTransactionHandler>.Instance);
        var publication = new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "shirts" }, ServiceId = "svc-1", ResourceId = "res-1", LayerIndex = 0 };
        var validation = new LayerValidationHelpers.MetadataV2ValidationResult(true, publication, CreateResource(), CreateService(), null);
        var resolved = new OgcFeatureIdentifierResolver.ResolvedFeature(
            42, new Feature { Id = 42, Geometry = null, Attributes = ImmutableDictionary<string, object?>.Empty });
        return (handler, new OgcFeaturesTransactionHandler.UpdateTarget(validation, (7, resolved), handler));
    }

    private static DefaultHttpContext CreateContext(string[] permissions, IFieldMaskSource? masks)
    {
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(new MetadataV2GraphSnapshot(new MetadataV2Graph(), "\"test\"", DateTimeOffset.UtcNow));
        var services = new ServiceCollection()
            .AddLogging()
            .AddOptions()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(graphProvider)
            .Configure<RbacOptions>(_ => { });
        if (masks is not null)
        {
            services.AddSingleton(masks);
        }

        var claims = permissions
            .Select(static p => new Claim("permission", p))
            .Append(new Claim(ClaimTypes.NameIdentifier, "caller-1"))
            .Append(new Claim("auth_type", LayerScopedWriteKey.AuthType));
        var identity = new ClaimsIdentity(claims, "ApiKey");
        CanonicalSecurityActor.StampAuthorityClaims(identity);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(identity),
            RequestServices = services.BuildServiceProvider(),
            Response = { Body = new MemoryStream() },
        };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        return context;
    }

    private static MetadataV2Object CreateResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "shirts" },
        Type = MetadataV2ObjectType.FeatureDataset,
        AccessPolicy = new AccessPolicy { AllowAnonymous = false },
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = "color", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "secret", Type = MetadataV2FieldType.String },
        ],
    };

    private static MetadataV2Service CreateService() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "parks" },
        AccessPolicy = new AccessPolicy { AllowAnonymous = false },
    };
}
