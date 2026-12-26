// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Api.Records;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Records;

[Protocol(TestProtocols.OgcApiRecords)]
public sealed class OgcRecordCustomFieldsTests
{
    [UnitTheory]
    [InlineData("\"Roads, paved\"", "Roads, paved")]
    [InlineData("Rivers,\"Roads, paved\"", "Roads, paved")]
    [InlineData("\"The \"\"old\"\" town\"", "The \"old\" town")]
    [InlineData("Rivers, Lakes", "Lakes")]
    public void Matches_ListedValues_SelectsThatValue(string filter, string theme)
        => Matches(filter, theme).Should().BeTrue();

    [UnitTheory]
    [InlineData("\"Roads, paved\"", "Roads")]
    [InlineData("Rivers,Lakes", "Roads")]
    public void Matches_ValueNotListed_IsLeftOut(string filter, string theme)
        => Matches(filter, theme).Should().BeFalse();

    private static bool Matches(string filter, string theme)
    {
        var request = new DefaultHttpContext().Request;
        request.QueryString = QueryString.Create("custom.theme", filter);
        var fields = OgcRecordCustomFields.ForRequest([new MetadataV2CustomFieldSchema { Name = "theme" }], request);

        return fields.Matches(new Dictionary<string, JsonElement> { ["theme"] = JsonSerializer.SerializeToElement(theme) });
    }
}
