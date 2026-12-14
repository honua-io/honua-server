// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Styling;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Styling;

[Trait("Component", "Styling")]
public sealed class GeoServicesClassSymbologyTests
{
    private const string MapLibreStyle = """{"version":8,"sources":{},"layers":[]}""";

    private const string CategoryDrawingInfo = """
        {
          "renderer": {
            "type": "uniqueValue",
            "field1": "category",
            "defaultSymbol": { "type": "esriSMS", "style": "esriSMSCircle", "color": [1, 2, 3, 255], "size": 8 },
            "defaultLabel": "Other",
            "uniqueValueInfos": [
              { "value": "restricted-class", "label": "Restricted", "symbol": { "type": "esriSMS", "style": "esriSMSSquare", "color": [1, 2, 3, 255], "size": 8 } }
            ]
          }
        }
        """;

    [UnitTest]
    public void Record_ClassifierFieldWithheld_TheSanitizedStyleCarriesNoClassValues()
    {
        var recorded = GeoServicesClassSymbology.Record(MapLibreStyle, JsonElement.Parse(CategoryDrawingInfo));

        var sanitized = StyleDocumentWithheldFields.WithoutWithheldMapLibre(
            recorded, new HashSet<string>(["category"], StringComparer.OrdinalIgnoreCase))!;

        recorded.Should().Contain("restricted-class");
        sanitized.Should().NotContain("restricted-class").And.NotContain("Restricted");
    }

    [UnitTest]
    public void Restore_SymbologyEntriesThatAreNotObjects_LeavesTheDrawingInfoUnchanged()
    {
        var metadata = JsonElement.Parse("""
            { "honua:geoservicesSymbology": { "default": null, "classes": { "restricted-class": 7 } } }
            """);
        var drawingInfo = JsonNode.Parse(CategoryDrawingInfo)!.ToJsonString();

        var restored = GeoServicesClassSymbology.Restore(drawingInfo, metadata);

        JsonNode.DeepEquals(JsonNode.Parse(restored), JsonNode.Parse(drawingInfo)).Should().BeTrue();
    }
}
