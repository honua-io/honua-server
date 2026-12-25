// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Admin.Domain;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private string LayerPath(PublishedLayerSummary layer) => $"/rest/services/{_serviceName}/FeatureServer/{layer.ServiceLayerIndex}";

    private Task<JsonDocument> QueryLayerAsync(PublishedLayerSummary layer, string parameters)
        => GetJsonAsync($"{LayerPath(layer)}/query?f=json&{parameters}");
}
