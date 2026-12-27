// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class OgcFeaturesSqlQueryParamsTests
{
    [UnitTest]
    public void ValidateItemsQueryParameters_AllowsViewParamsPrefixedAndNonCollidingBareSqlParams()
    {
        using var services = CreateValidationServices();
        var (resource, binding, exposed) = CreateSqlQueryCollection();
        var context = new OgcFeaturesUtilities.ItemsQueryValidationContext(exposed, binding);

        var validRequest = CreateRequest(services, "?viewparams=min_pop:100&sqlParam.region=oahu&min_pop=200&limit=10");
        var unknownRequest = CreateRequest(services, "?not_a_param=1");

        OgcFeaturesUtilities.ValidateItemsQueryParameters(validRequest, resource, context).Should().BeNull();
        OgcFeaturesUtilities.ValidateItemsQueryParameters(unknownRequest, resource, context).Should().NotBeNull();
    }

    [UnitTest]
    public void ValidateItemQueryParameters_AllowsSqlParamsAndRejectsUnknownParams()
    {
        using var services = CreateValidationServices();
        var (_, binding, _) = CreateSqlQueryCollection();

        var validRequest = CreateRequest(services, "?sqlParam.min_pop=500&region=maui&f=json");
        var unknownRequest = CreateRequest(services, "?bogus=1");

        OgcFeaturesUtilities.ValidateItemQueryParameters(validRequest, binding).Should().BeNull();
        OgcFeaturesUtilities.ValidateItemQueryParameters(unknownRequest, binding).Should().NotBeNull();
    }

    [UnitTest]
    public void ResolveOgcSqlQueryParameters_SupportsViewParamsPrefixedAndBareWithoutStealingQueryableFields()
    {
        using var services = CreateValidationServices();
        var (resource, binding, exposed) = CreateSqlQueryCollection();
        var target = new OgcFeaturesQueryHandler.OgcItemsSqlQueryTarget
        {
            Resource = resource,
            ExposedFields = exposed,
            StorageBinding = binding
        };

        var viaViewParams = OgcFeaturesQueryHandler.ResolveOgcSqlQueryParameters(
            CreateRequest(services, "?viewparams=min_pop:5000;region:oahu"), target);
        viaViewParams.IsValid.Should().BeTrue();
        viaViewParams.Parameters!.GetValueOrDefault("min_pop").Should().Be("5000");
        viaViewParams.Parameters.GetValueOrDefault("region").Should().Be("oahu");

        // "region" is also a simple queryable schema field on resource, so bare ?region=maui stays a field filter
        // while sqlParam.region explicitly binds the SQL query parameter.
        var bareFieldCollision = OgcFeaturesQueryHandler.ResolveOgcSqlQueryParameters(
            CreateRequest(services, "?region=maui&min_pop=9000"), target);
        bareFieldCollision.IsValid.Should().BeTrue();
        bareFieldCollision.Parameters!.GetValueOrDefault("min_pop").Should().Be("9000");
        bareFieldCollision.Parameters.GetValueOrDefault("region").Should().Be("all");

        var explicitPrefixed = OgcFeaturesQueryHandler.ResolveOgcSqlQueryParameters(
            CreateRequest(services, "?region=maui&sqlParam.region=kauai"), target);
        explicitPrefixed.IsValid.Should().BeTrue();
        explicitPrefixed.Parameters!.GetValueOrDefault("region").Should().Be("kauai");
    }

    [UnitTest]
    public void ResolveOgcItemSqlQueryParameters_RejectsInvalidRegexOrTypeValue()
    {
        using var services = CreateValidationServices();
        var (_, binding, _) = CreateSqlQueryCollection();

        var badType = OgcFeaturesQueryHandler.ResolveOgcItemSqlQueryParameters(
            CreateRequest(services, "?min_pop=abc"),
            binding);
        var badPattern = OgcFeaturesQueryHandler.ResolveOgcItemSqlQueryParameters(
            CreateRequest(services, "?sqlParam.region=UPPER_123"),
            binding);
        var duplicateParam = OgcFeaturesQueryHandler.ResolveOgcItemSqlQueryParameters(
            CreateRequest(services, "?sqlParam.region=oahu&sqlParam.region=maui"),
            binding);

        badType.IsValid.Should().BeFalse();
        badPattern.IsValid.Should().BeFalse();
        duplicateParam.IsValid.Should().BeFalse();
    }

    [UnitTest]
    public void SqlQueryParameterScope_PushAndDispose_RestoresAmbientParameters()
    {
        var outer = SqlQueryParameterValues.FromDictionary(new Dictionary<string, string> { ["min_pop"] = "10" });
        var inner = SqlQueryParameterValues.FromDictionary(new Dictionary<string, string> { ["min_pop"] = "20" });

        SqlQueryParameterScope.Current.Should().BeNull();
        using (SqlQueryParameterScope.Push(outer))
        {
            SqlQueryParameterScope.Current.Should().Be(outer);
            using (SqlQueryParameterScope.Push(inner))
            {
                SqlQueryParameterScope.Current.Should().Be(inner);
            }

            SqlQueryParameterScope.Current.Should().Be(outer);
        }

        SqlQueryParameterScope.Current.Should().BeNull();
    }

    private static ServiceProvider CreateValidationServices()
        => new ServiceCollection()
            .AddLogging()
            .AddOptions()
            .AddValidationServices()
            .BuildServiceProvider();

    private static HttpRequest CreateRequest(IServiceProvider services, string queryString)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.QueryString = new QueryString(queryString);
        return context.Request;
    }

    private static (MetadataV2Object Resource, MetadataV2StorageBinding Binding, OgcExposedFieldMapping Exposed)
        CreateSqlQueryCollection()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "cities" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "region", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer }
            ]
        };

        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "b-1", Name = "b-1" },
            ResourceId = resource.Metadata.Id,
            StorageLayerId = 1,
            StorageType = MetadataV2StorageType.SqlQuery,
            SqlQuery = new MetadataV2SqlQueryBinding
            {
                Sql = "SELECT objectid, region, population FROM cities WHERE population >= %min_pop% AND (%region% = 'all' OR region = %region%)",
                Parameters =
                [
                    new SqlQueryParameterDefinition { Name = "min_pop", DataType = SqlQueryParameterType.Int, DefaultValue = "100" },
                    new SqlQueryParameterDefinition { Name = "region", DataType = SqlQueryParameterType.Text, DefaultValue = "all", ValidationPattern = "[a-z]+" }
                ]
            }
        };

        return (resource, binding, OgcExposedFieldMapping.For(resource));
    }
}
