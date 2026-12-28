// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.AnalysisContent;
using Honua.Core.Features.AnalysisContent;
using Honua.Core.Features.AnalysisContent.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.AnalysisContent;

[Protocol(TestProtocols.Admin)]
public sealed class AnalysisContentPreviewSerializationTests
{
    [UnitTest]
    public void AnalysisContentApiJsonContext_SerializesProviderDateTimeAndNumericPreviewAttributes()
    {
        var preview = CreateProviderTypedPreview();

        var json = JsonSerializer.Serialize(preview, AnalysisContentApiJsonContext.Default.SavedQueryPreviewResult);

        AssertSerializedPreviewAttributes(json);
    }

    [UnitTest]
    public void AnalysisContentJsonContext_SerializesProviderDateTimeAndNumericPreviewAttributes()
    {
        var preview = CreateProviderTypedPreview();

        var json = JsonSerializer.Serialize(preview, AnalysisContentJsonContext.Default.SavedQueryPreviewResult);

        AssertSerializedPreviewAttributes(json);
    }

    private static SavedQueryPreviewResult CreateProviderTypedPreview()
    {
        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add("calendar_date", new DateOnly(2026, 12, 24))
            .Add("wall_time", new TimeOnly(14, 30, 45))
            .Add("mysql_datetime", new DateTime(2026, 12, 24, 14, 30, 45, DateTimeKind.Utc))
            .Add("observed_at", new DateTimeOffset(2026, 12, 24, 14, 30, 45, TimeSpan.Zero))
            .Add("mysql_time", new TimeSpan(14, 30, 45))
            .Add("amount", 1234.56m)
            .Add("score", 98.5d)
            .Add("record_guid", Guid.Parse("11111111-2222-3333-4444-555555555555"));

        var feature = new Feature
        {
            Id = 42,
            Geometry = null,
            Attributes = attributes
        };

        return new SavedQueryPreviewResult
        {
            PreviewArtifactId = "preview-1",
            ItemId = "item-1",
            Version = 1,
            LayerId = 7,
            Features = [SavedQueryPreviewFeature.FromFeature(feature)],
            TotalCount = 1,
            ExceededPreviewLimit = false,
            Binding = new ArtifactBindingRef
            {
                ArtifactId = "preview-1",
                SourceItemId = "item-1",
                SourceVersion = 1,
                SourceVersionId = "ver-1",
                Role = "preview",
                TargetKind = "map",
                TargetSlot = "source"
            }
        };
    }

    private static void AssertSerializedPreviewAttributes(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var features = doc.RootElement.GetProperty("features");
        features.GetArrayLength().Should().Be(1);

        var attrs = features[0].GetProperty("attributes");
        attrs.GetProperty("calendar_date").GetString().Should().Be("2026-12-24");
        attrs.GetProperty("wall_time").GetString().Should().Be("14:30:45");
        attrs.GetProperty("mysql_datetime").GetString().Should().Be("2026-12-24T14:30:45Z");
        attrs.GetProperty("observed_at").GetString().Should().Be("2026-12-24T14:30:45+00:00");
        attrs.GetProperty("mysql_time").GetString().Should().Be("14:30:45");
        attrs.GetProperty("amount").GetDecimal().Should().Be(1234.56m);
        attrs.GetProperty("score").GetDouble().Should().Be(98.5d);
        attrs.GetProperty("record_guid").GetString().Should().Be("11111111-2222-3333-4444-555555555555");
    }
}
