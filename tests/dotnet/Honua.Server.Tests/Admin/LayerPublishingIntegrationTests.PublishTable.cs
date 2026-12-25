// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private async Task<PublishedLayerSummary> PublishTableAsync(string table, string primaryKey)
    {
        var published = await PublishLayerAsync(new PublishLayerRequest
        {
            Schema = "public",
            Table = table,
            LayerName = table,
            PrimaryKey = primaryKey,
            Fields = [],
            ServiceName = _serviceName,
            Enabled = true
        });
        TrackPublishedLayer(published);
        return published;
    }
}
