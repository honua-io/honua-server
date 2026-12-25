// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Validation;
using Honua.Core.Queries.Filters;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OgcApi.UnitTests.Features.Services;

[Protocol(TestProtocols.OgcApiFeatures)]
[Operation(Operations.Query)]
public sealed class OgcFeaturesQueryParameterAdapterTests
{
    private static readonly MetadataV2Object Resource = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "places", Name = "Places" },
        Type = MetadataV2ObjectType.FeatureDataset,
        SchemaFields =
        [
            new MetadataV2Field { Name = "public_id", Type = MetadataV2FieldType.String, SemanticRoles = ["id.primary"] },
            new MetadataV2Field { Name = "notes", Type = MetadataV2FieldType.String }
        ]
    };

    private readonly IFieldMaskSource _masks = Substitute.For<IFieldMaskSource>();
    private readonly IFilterExpressionTranslator _translator = Substitute.For<IFilterExpressionTranslator>();

    [UnitTest]
    public async Task ConvertAsync_PublicationAliasAndMappedId_UsePhysicalNamesAndPreserveSortPrecedence()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var parameters = new OgcFeaturesQueryParameters
        {
            Request = context.Request,
            FieldAliases = new Dictionary<string, string> { ["notes"] = "description" },
            Properties = "description,notes",
            Sortby = "-DESCRIPTION,+id"
        };
        var input = await OgcFeaturesQueryInput.ResolveAsync(parameters, Resource, CancellationToken.None);
        var binding = new MetadataV2StorageBinding { StorageType = MetadataV2StorageType.RelationalTable };

        var result = await input.ConvertAsync(CreateAdapter(), binding, CancellationToken.None);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        var query = result.Query!.Value;
        Assert.Equal("notes", Assert.Single(query.OutFields!.Value));
        Assert.Collection(query.OrderBy!.Value,
            first =>
            {
                Assert.Equal("notes", first.Field);
                Assert.False(first.Ascending);
            },
            second =>
            {
                Assert.Equal("public_id", second.Field);
                Assert.True(second.Ascending);
            });
    }

    [UnitTheory]
    [InlineData("description", null, "Unknown properties field 'description'.")]
    [InlineData(null, "-description", "Unknown sortby value: description")]
    public async Task ConvertAsync_MaskedPublicationAlias_RejectsProjectionAndSorting(
        string? properties, string? sortby, string expectedError)
    {
        _masks.ResolveAsync(Resource, CancellationToken.None).Returns(ImmutableArray.Create("notes"));
        using var services = new ServiceCollection().AddSingleton(_masks).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var parameters = new OgcFeaturesQueryParameters
        {
            Request = context.Request,
            FieldAliases = new Dictionary<string, string> { ["notes"] = "description" },
            Properties = properties,
            Sortby = sortby
        };

        var result = await CreateAdapter().ConvertAsync(parameters, Resource);

        Assert.False(result.IsSuccess);
        Assert.Equal(expectedError, result.ErrorMessage);
    }

    [UnitTheory]
    [InlineData("total")]
    [InlineData("-amount")]
    public async Task ConvertAsync_ComputedField_AllowsProjectionButRejectsPhysicalAndAliasedSorts(string sortby)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var resource = Resource with
        {
            SchemaFields =
            [
                .. Resource.SchemaFields,
                new MetadataV2Field { Name = "total", Type = MetadataV2FieldType.Double, Expression = "1 + 1" }
            ]
        };
        var parameters = new OgcFeaturesQueryParameters
        {
            Request = context.Request,
            FieldAliases = new Dictionary<string, string> { ["total"] = "amount" },
            Properties = "amount"
        };
        var adapter = CreateAdapter();

        var projection = await adapter.ConvertAsync(parameters, resource);
        var sorted = await adapter.ConvertAsync(parameters with { Sortby = sortby }, resource);

        Assert.True(projection.IsSuccess, projection.ErrorMessage);
        Assert.Equal("total", Assert.Single(projection.Query!.Value.OutFields!.Value));
        Assert.False(sorted.IsSuccess);
        Assert.Equal($"Unknown sortby value: {sortby.TrimStart('-')}", sorted.ErrorMessage);
    }

    [UnitTest]
    public async Task ConvertAsync_CustomAdapter_ReceivesOriginalParametersAndResource()
    {
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        _masks.ResolveAsync(Resource, token).Returns(ImmutableArray.Create("notes"));
        using var services = new ServiceCollection().AddSingleton(_masks).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var parameters = new OgcFeaturesQueryParameters { Request = context.Request, Properties = "public_id" };
        var adapter = Substitute.For<IQueryParameterAdapter<OgcFeaturesQueryParameters>>();
        var customResult = QueryAdapterResult.Failure("Custom validation failed.");
        adapter.ConvertAsync(parameters, Resource, token).Returns(customResult);

        var input = await OgcFeaturesQueryInput.ResolveAsync(parameters, Resource, token);
        var result = await input.ConvertAsync(adapter, token);

        Assert.Same(customResult, result);
        await adapter.Received(1).ConvertAsync(parameters, Resource, token);
        await _masks.Received(1).ResolveAsync(Resource, token);
    }

    [UnitTest]
    public async Task ConvertAsync_StandaloneCalls_ResolveCurrentMaskEveryTime()
    {
        _masks.ResolveAsync(Resource, CancellationToken.None)
            .Returns(ImmutableArray.Create("notes"), ImmutableArray<string>.Empty);
        using var services = new ServiceCollection().AddSingleton(_masks).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var parameters = new OgcFeaturesQueryParameters { Request = context.Request, Properties = "notes" };
        var adapter = CreateAdapter();

        var masked = await adapter.ConvertAsync(parameters, Resource);
        var visible = await adapter.ConvertAsync(parameters, Resource);

        Assert.False(masked.IsSuccess);
        Assert.Equal("Unknown properties field 'notes'.", masked.ErrorMessage);
        Assert.True(visible.IsSuccess, visible.ErrorMessage);
        await _masks.Received(2).ResolveAsync(Resource, CancellationToken.None);
    }

    [UnitTest]
    public async Task ConvertAsync_RefusedLayer_PropagatesDenialBeforeQueryValidation()
    {
        _masks.ResolveAsync(Resource, CancellationToken.None)
            .Returns(Task.FromException<ImmutableArray<string>>(new ResourceAccessDeniedException()));
        using var services = new ServiceCollection().AddSingleton(_masks).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var parameters = new OgcFeaturesQueryParameters { Request = context.Request, Ids = "a,,b" };

        await Assert.ThrowsAsync<ResourceAccessDeniedException>(() => CreateAdapter().ConvertAsync(parameters, Resource));
    }

    [UnitTest]
    public async Task ConvertAsync_MaskedProperty_TranslatesPublicIdsAgainstOriginalResource()
    {
        _masks.ResolveAsync(Resource, CancellationToken.None).Returns(ImmutableArray.Create("notes"));
        _translator.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(new SqlFragment("public_id = @p0", ["place-1"]));
        using var services = new ServiceCollection().AddSingleton(_masks).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var parameters = new OgcFeaturesQueryParameters { Request = context.Request, Ids = "place-1" };

        var result = await CreateAdapter().ConvertAsync(parameters, Resource);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        _translator.Received(1).Translate(Arg.Any<FilterExpression>(), Arg.Is<MetadataV2Object>(r => ReferenceEquals(r, Resource)));
    }

    private OgcFeaturesQueryParameterAdapter CreateAdapter()
    {
        var filters = Substitute.For<IFilterExpressionService>();
        filters.Parse(FilterLanguage.Cql2Text, null).Returns(FilterParseResult.Success(null));
        return new OgcFeaturesQueryParameterAdapter(
            new OgcFilterProcessor(filters, new WellKnownCrsRegistry(), NullLogger<OgcFilterProcessor>.Instance),
            new CommonQueryValidator(Options.Create(new LimitsOptions())),
            _translator,
            NullLogger<OgcFeaturesQueryParameterAdapter>.Instance);
    }
}
