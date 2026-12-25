// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Publishing.Content;
using Honua.Core.Features.Publishing.Content.Domain;
using Honua.Core.Features.Publishing.Content.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Publishing.Content;

public sealed partial class ContentPublicationServiceTests
{
    [UnitTest]
    [Operation(Operations.Create)]
    public async Task EnsureCanPublish_RefusesWhatPublishRefuses_AndPublishesNothing()
    {
        var (service, _) = CreateService(GraphWith("res.known"));
        await service.PublishAsync(MapAt("taken"), Actor, null);
        var unknownDataset = MapAt("orphan") with
        {
            Dependencies = [new ContentPublicationDependencyRef { Kind = ContentPublicationDependencyKind.Dataset, RefId = "res.unknown" }],
        };
        var impossibleView = MapAt("nowhere") with
        {
            DefaultViewBbox = new ContentPublicationBbox { Crs = "EPSG:4326", MinX = -200, MinY = 0, MaxX = 10, MaxY = 10 },
        };

        await Refusal(MapAt("taken")).Should().ThrowAsync<ContentPublicationConflictException>();
        await Refusal(MapAt("Not A Slug")).Should().ThrowAsync<ContentPublicationValidationException>();
        await Refusal(impossibleView).Should().ThrowAsync<ContentPublicationValidationException>();
        await Refusal(unknownDataset).Should().ThrowAsync<ContentPublicationDependencyException>();
        await Refusal(MapAt("free")).Should().NotThrowAsync();
        await service.PublishAsync(MapAt("free"), Actor, null);

        Func<Task> Refusal(PublishContentRequest request) => () => service.EnsureCanPublishAsync(request);
    }

    private static PublishContentRequest MapAt(string routeSlug) => new() { Kind = ContentPublicationKind.Map, RouteSlug = routeSlug };
}
