// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

public sealed class StyleDocumentSharedStorageLayerTests
{
    private const int SharedStorageLayerId = 41;
    private const string LayerStyleId = "style-layer-41";
    private const string CatalogStyleId = "districts";
    private const string OpenResourceId = "open";
    private const string MaskedResourceId = "masked";

    [UnitTheory]
    [InlineData(LayerStyleId, OpenResourceId, MaskedResourceId)]
    [InlineData(LayerStyleId, MaskedResourceId, OpenResourceId)]
    [InlineData(CatalogStyleId, OpenResourceId, MaskedResourceId)]
    [InlineData(CatalogStyleId, MaskedResourceId, OpenResourceId)]
    public async Task WithoutWithheldStylesheetAsync_ResourcesShareAStorageLayerId_WithholdsTheFieldsOfEach(
        string styleId, string first, string second)
    {
        const string style = """
            {"version":8,"layers":[
              {"id":"classes","type":"circle","paint":{"circle-radius":4,"circle-color":["match",["get","notes"],"Confidential","#f00","#00f"]}},
              {"id":"names","type":"symbol","layout":{"text-field":"{name}"}}]}
            """;
        using var services = CreateServices(first, second);

        var stylesheet = await StyleDocumentWithheldFields.WithoutWithheldStylesheetAsync(
            new DefaultHttpContext { RequestServices = services },
            styleId,
            new OgcStylesheet(style, "application/json", OgcStyleEncoding.GlStyle));

        var served = stylesheet.Content;
        served.Should().Contain("circle-radius").And.Contain("{name}");
        served.Should().NotContain("notes").And.NotContain("Confidential");
    }

    private static ServiceProvider CreateServices(string first, string second)
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<MetadataV2Object>().Metadata.Id == MaskedResourceId ? ["notes"] : []);
        var catalog = Substitute.For<IStyleCatalog>();
        catalog.ListAssociationsAsync(Arg.Any<CancellationToken>())
            .Returns([new StyleLayerAssociation(SharedStorageLayerId, CatalogStyleId, Ordinal: 0)]);

        var services = new ServiceCollection();
        services.AddSingleton<IMetadataV2GraphProvider>(new TestMetadataV2GraphBuilder()
            .AddResource(first, first)
            .AddResource(second, second)
            .AddStorageBinding($"{first}-binding", first, first, storageLayerId: SharedStorageLayerId)
            .AddStorageBinding($"{second}-binding", second, second, storageLayerId: SharedStorageLayerId)
            .BuildProvider());
        services.AddSingleton(masks);
        services.AddSingleton(catalog);
        return services.BuildServiceProvider();
    }
}
