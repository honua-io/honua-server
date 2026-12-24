// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed class DiscoveryMetadataSerializationTests
{
    private static readonly string[] OptionalFields =
    [
        "themes", "language", "license", "attribution", "publisher",
        "contactPoint", "fees", "accessConstraints", "links",
    ];

    [UnitTest]
    public void TypedRequest_OmittedFields_RemainOmittedAfterRoundTrip()
    {
        var request = new DiscoveryMetadataUpdateRequest { Etag = "revision" };
        using var json = RoundTrip(request);
        foreach (var field in OptionalFields)
        {
            json.RootElement.TryGetProperty(field, out _).Should().BeFalse();
        }
    }

    [UnitTest]
    public void TypedRequest_ExplicitNulls_RemainPresentAfterRoundTrip()
    {
        var request = new DiscoveryMetadataUpdateRequest
        {
            Etag = "revision",
            Themes = null,
            Language = null,
            License = null,
            Attribution = null,
            Publisher = null,
            ContactPoint = null,
            Fees = null,
            AccessConstraints = null,
            Links = null,
        };
        using var json = RoundTrip(request);
        foreach (var field in OptionalFields)
        {
            json.RootElement.GetProperty(field).ValueKind.Should().Be(JsonValueKind.Null);
        }
    }

    [UnitTest]
    public void TypedRequest_EmptyArrays_RemainPresentAfterRoundTrip()
    {
        var request = new DiscoveryMetadataUpdateRequest { Etag = "revision", Themes = [], Links = [] };
        using var json = RoundTrip(request);
        json.RootElement.GetProperty("themes").GetArrayLength().Should().Be(0);
        json.RootElement.GetProperty("links").GetArrayLength().Should().Be(0);
    }

    [UnitTest]
    public void WebOptions_NestedPascalCaseMembers_PopulateCanonicalFields()
    {
        var context = new DiscoveryMetadataJsonContext(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var request = JsonSerializer.Deserialize("""
            {"ETAG":"revision","ContactPoint":{"Name":"GIS","Email":"gis@example.com","Phone":"+1-555-0100"},
             "Links":[{"Href":"https://example.com/data","Rel":"describedby"}]}
            """, context.DiscoveryMetadataUpdateRequest)!;
        request.TitleSpecified.Should().BeFalse();
        request.DescriptionSpecified.Should().BeFalse();
        request.KeywordsSpecified.Should().BeFalse();
        request.ContactPoint!.Name.Should().Be("GIS");
        request.ContactPoint.Email.Should().Be("gis@example.com");
        request.ContactPoint.Phone.Should().Be("+1-555-0100");
        request.Links.Should().ContainSingle().Which.Href.Should().Be("https://example.com/data");
        request.Links![0].Rel.Should().Be("describedby");
    }

    [UnitTest]
    public void WebOptions_ExplicitNullTitleDescriptionKeywords_MarksSpecifiedTrue()
    {
        var context = new DiscoveryMetadataJsonContext(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var request = JsonSerializer.Deserialize(
            """{"etag":"revision","title":null,"description":null,"keywords":null}""",
            context.DiscoveryMetadataUpdateRequest)!;
        request.TitleSpecified.Should().BeTrue();
        request.Title.Should().BeNull();
        request.DescriptionSpecified.Should().BeTrue();
        request.Description.Should().BeNull();
        request.KeywordsSpecified.Should().BeTrue();
        request.Keywords.Should().BeNull();
    }

    [UnitTest]
    public void TypedRequest_OmittedTitleDescriptionKeywords_RemainUnspecifiedAfterRoundTrip()
    {
        var typeInfo = DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest;
        var original = new DiscoveryMetadataUpdateRequest { Etag = "revision" };
        var json = JsonSerializer.Serialize(original, typeInfo);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.TryGetProperty("title", out _).Should().BeFalse();
        doc.RootElement.TryGetProperty("description", out _).Should().BeFalse();
        doc.RootElement.TryGetProperty("keywords", out _).Should().BeFalse();

        var restored = JsonSerializer.Deserialize(json, typeInfo)!;
        restored.TitleSpecified.Should().BeFalse();
        restored.DescriptionSpecified.Should().BeFalse();
        restored.KeywordsSpecified.Should().BeFalse();
    }

    [UnitTest]
    public void Read_NullEtag_ThrowsJsonException()
    {
        var typeInfo = DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest;
        var act = () => JsonSerializer.Deserialize("""{"etag":null}""", typeInfo);
        act.Should().Throw<JsonException>();
    }

    private static JsonDocument RoundTrip(DiscoveryMetadataUpdateRequest request)
    {
        var typeInfo = DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest;
        var restored = JsonSerializer.Deserialize(JsonSerializer.Serialize(request, typeInfo), typeInfo)!;
        return JsonDocument.Parse(JsonSerializer.Serialize(restored, typeInfo));
    }
}
