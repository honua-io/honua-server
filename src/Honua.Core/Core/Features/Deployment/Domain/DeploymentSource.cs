// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Deployment.Domain;

public sealed record DeploymentSource
{
    public required DeploymentSourceKind Kind { get; init; }

    public required string SourceId { get; init; }

    public string? PublishedServiceId { get; init; }

    public string? MapId { get; init; }

    public string? AppId { get; init; }

    public static DeploymentSource FromPublishedService(string publishedServiceId)
        => new()
        {
            Kind = DeploymentSourceKind.PublishedService,
            SourceId = publishedServiceId,
            PublishedServiceId = publishedServiceId
        };

    public static DeploymentSource FromMap(string mapId)
        => new()
        {
            Kind = DeploymentSourceKind.Map,
            SourceId = mapId,
            MapId = mapId
        };

    public static DeploymentSource FromApp(
        string appId,
        string? mapId = null,
        string? publishedServiceId = null)
        => new()
        {
            Kind = DeploymentSourceKind.App,
            SourceId = appId,
            AppId = appId,
            MapId = mapId,
            PublishedServiceId = publishedServiceId
        };
}
