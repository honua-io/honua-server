// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Collection("Database")]
[Protocol(TestProtocols.Wms13)]
public sealed class OgcClassicWmsTemporalTests : IAsyncLifetime
{
    private const string RelatedLayerName = $"{WebAppFixture.TestServiceId}:Related_Test_Layer_1";
    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync() => await _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetCapabilities_TimeAwareLayer_AdvertisesTimeDimension()
    {
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetCapabilities");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        // Continuous time dimension with ISO 8601 units; the asterisked default and
        // extent are populated from the layer's resolved temporal range.
        content.Should().Contain("<Dimension name=\"time\" units=\"ISO8601\"");
        content.Should().Contain("multipleValues=\"false\"");
        content.Should().Contain("nearestValue=\"true\"");
        // The design calls for a continuous interval, and WMS 1.3.0 Annex C spells that
        // "min/max/0" - the third element is a resolution and the literal 0 declares
        // every instant available. "PT0S", a zero-length ISO 8601 duration, is not
        // a valid resolution: desktop GSR clients reject the dimension and reports the
        // layer as not time-enabled, while QGIS tolerates it.
        content.Should().Contain("/0</Dimension>");
        content.Should().NotContain("PT0S");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetCapabilities_NonTimeAwareLayer_DoesNotAdvertiseTimeDimension()
    {
        // Without explicit TimeInfo metadata the layer must NOT advertise the time
        // dimension, even though the seeded schema has DateTime/Date columns.
        await ClearLayerTemporalAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetCapabilities");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().NotContain("<Dimension name=\"time\"");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_TimeAwareLayer_WithIsoInstant_ReturnsImage()
    {
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png&TIME=2024-06-15T12:00:00Z");

        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(content));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_TimeAwareLayer_WithIso8601Interval_ReturnsImage()
    {
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png&TIME=2024-01-01T00:00:00Z/2024-12-31T23:59:59Z");

        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(bytes));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        bytes.Should().StartWith([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_TimeAwareLayer_WithMalformedTime_ReturnsServiceException()
    {
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png&TIME=not-a-time");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/xml");
        content.Should().Contain("ServiceExceptionReport");
        content.Should().Contain("InvalidDimensionValue");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_NonTimeAwareLayer_WithTime_IgnoresTimeAndReturnsImage()
    {
        await ClearLayerTemporalAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png&TIME=2024-06-15T12:00:00Z");

        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(content));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_MixedTimeAndNonTimeLayers_WithTime_IgnoresTimeForNonTimeLayer()
    {
        await ConfigureLayerAsTimeAwareAsync();
        _fixture.UpdateV2ResourceMetadata(1, clearTemporal: true);

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName},{RelatedLayerName}&STYLES=,&FORMAT=image/png&TIME=2024-06-15T12:00:00Z");

        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(content));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_TimeAwareLayer_WithoutTime_ReturnsImage()
    {
        // Non-regression: TIME is optional. Omitting it must still return imagery.
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png");

        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(bytes));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        bytes.Should().StartWith([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        response.Headers.GetValues("Warning").Should().ContainSingle(value => value.Contains("Default value used", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_TimeInterval_UsesAdvertisedDefaultWithoutNearestSubstitution()
    {
        await ConfigureLayerWithIntervalAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png");

        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(bytes));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        bytes.Should().StartWith([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        response.Headers.GetValues("Warning").Should().ContainSingle(value => value.Contains("Default value used", StringComparison.Ordinal));
        response.Headers.GetValues("Warning").Should().NotContain(value => value.Contains("Nearest value used", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_InstantWithinRowInterval_RendersWithoutNearestSubstitution()
    {
        await ConfigureLayerWithIntervalAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png&TIME=2023-07-01T00:00:00Z");

        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(bytes));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        bytes.Should().StartWith([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        response.Headers.Contains("Warning").Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetCapabilities_InvalidEndTimeField_DoesNotAdvertiseTimeDimension()
    {
        // Capabilities-side parity for WMTS: when the configured EndTimeField
        // does not resolve to a Date/DateTime attribute,
        // TryResolveTemporalRangeV2Async returns null and the WMS handler must
        // not emit a <Dimension name="time">. The contract documented in
        // docs/gis/temporal-animation-api.md says capabilities and the request
        // path agree.
        await ConfigureLayerWithInvalidEndTimeFieldAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetCapabilities");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().NotContain("<Dimension name=\"time\"");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_InvalidEndTimeField_WithTime_IgnoresTimeAndReturnsImage()
    {
        // Companion to the GetCapabilities case: when capabilities does not
        // advertise a time dimension because EndTimeField is misconfigured,
        // GetMap must ignore TIME because the resource does not advertise a
        // resolvable time dimension.
        await ConfigureLayerWithInvalidEndTimeFieldAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png&TIME=2024-06-15T12:00:00Z");

        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(content));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_InvalidStartTimeField_WithTime_IgnoresTimeAndReturnsImage()
    {
        // A resource whose temporal metadata does not resolve does not advertise
        // a TIME dimension, so WMS C.3.5 requires TIME to be ignored.
        await ConfigureLayerWithInvalidStartTimeFieldAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png&TIME=2024-06-15T12:00:00Z");

        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(content));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetFeatureInfo_NonTimeAwareLayer_WithTime_IgnoresTime()
    {
        await ClearLayerTemporalAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetFeatureInfo&VERSION=1.3.0&BBOX=-180,-90,180,90&CRS=CRS:84&WIDTH=256&HEIGHT=256&LAYERS={WebAppFixture.TestOgcLayerName}&QUERY_LAYERS={WebAppFixture.TestOgcLayerName}&INFO_FORMAT=text/plain&I=41&J=74&TIME=2024-06-15T12:00:00Z");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/plain");
        content.Should().NotContain("ServiceExceptionReport");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_InvalidLayer_WithBlankExceptions_ReturnsHttp200Image()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=32&HEIGHT=32&CRS=EPSG:4326&LAYERS=does-not-exist&STYLES=&FORMAT=image/png&EXCEPTIONS=application/vnd.ogc.se_blank");

        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(content));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_TimeAwareLayer_WithUnmatchedInstant_UsesNearestAndWarns()
    {
        await ConfigureLayerAsTimeAwareAsync();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png&TIME=2024-06-15T12:00:00Z");

        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(bytes));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        bytes.Should().StartWith([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        response.Headers.GetValues("Warning").Should().ContainSingle(value => value.Contains("Nearest value used", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_CiteAutosLayer_WithTimeCurrent_BypassesGenericParser()
    {
        // The generic OgcTemporalFilterParser must be bypassed when the request
        // targets a layer that declares its own time dimension, or it would
        // reject tokens like "current".
        _fixture.SetV2ResourceExtension(WebAppFixture.TestLayerId, "wms", DeclaredDimensionJson.WmsTime);

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png&TIME=current");

        // Without the bypass this would be HTTP 400 with InvalidDimensionValue
        // because OgcTemporalFilterParser cannot parse "current". The bypass
        // lets the request fall through to standard rendering, so the
        // response is the layer's full-extent image.
        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(content));
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_CiteAutosMixedWithRegularLayer_RejectsUnparseableTime()
    {
        // The declared-time bypass leaves TIME forms like "current" or CSV instants
        // unparsed when the *entire* request targets layers that declare their own
        // time dimension. A mixed request (such a layer + a normal
        // layer) cannot rely on the bypass — TIME=current does not apply to a
        // regular layer's temporal column, so silently dropping TIME for the
        // normal layer would diverge from the documented temporal contract.
        // The handler must reject the request with InvalidDimensionValue
        // instead of returning a (null, null) filter array for everyone.
        await ConfigureLayerAsTimeAwareAsync();

        // Declare a time dimension on layer 1 so the request can mix both layers
        // in a single LAYERS= argument while keeping the default layer time-aware.
        _fixture.SetV2ResourceExtension(1, "wms", DeclaredDimensionJson.WmsTime);

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName},{RelatedLayerName}&STYLES=,&FORMAT=image/png&TIME=current");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        content.Should().Contain("ServiceExceptionReport");
        content.Should().Contain("InvalidDimensionValue");
    }

    [IntegrationTest]
    [Operation(Operations.Wms)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wms_GetMap_CiteAutosLayer_WithCsvTimeInstants_BypassesGenericParser()
    {
        // Comma-separated TIME instants are valid for a declared multi-value
        // dimension but rejected by OgcTemporalFilterParser (only RFC 3339
        // instants/intervals). Verify the bypass also covers this form.
        _fixture.SetV2ResourceExtension(WebAppFixture.TestLayerId, "wms", DeclaredDimensionJson.WmsTime);

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0&BBOX=-90,-180,90,180&WIDTH=256&HEIGHT=256&CRS=EPSG:4326&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png&TIME=2000-01-01T00:00:00Z,2000-01-01T00:00:30Z");

        var content = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(content));
    }

    private Task ConfigureLayerAsTimeAwareAsync()
    {
        // Time info lives on MetadataV2Object.Temporal.
        // Use the seeded "timestamp" DateTime field on the shared test layer; resolvers
        // emit an extent only when the field resolves to a real Date/DateTime attribute.
        _fixture.UpdateV2ResourceMetadata(
            WebAppFixture.TestLayerId,
            temporal: new MetadataV2ObjectTemporal { StartTimeField = "timestamp" });
        return Task.CompletedTask;
    }

    private Task ConfigureLayerWithIntervalAsync()
    {
        _fixture.UpdateV2ResourceMetadata(
            WebAppFixture.TestLayerId,
            temporal: new MetadataV2ObjectTemporal
            {
                StartTimeField = "timestamp",
                EndTimeField = "event_date",
            });
        return Task.CompletedTask;
    }

    private Task ConfigureLayerWithInvalidEndTimeFieldAsync()
    {
        // Valid StartTimeField + an EndTimeField that does not resolve to a
        // Date/DateTime attribute: simulates the misconfiguration that the
        // metadata update path allows today (no field-type validation). The
        // capabilities/request gate must treat this layer as not time-aware.
        _fixture.UpdateV2ResourceMetadata(
            WebAppFixture.TestLayerId,
            temporal: new MetadataV2ObjectTemporal
            {
                StartTimeField = "timestamp",
                EndTimeField = "name",
            });
        return Task.CompletedTask;
    }

    private Task ConfigureLayerWithInvalidStartTimeFieldAsync()
    {
        // The seeded "name" attribute is a string column, not a Date/DateTime,
        // so configuring it as StartTimeField simulates the misconfiguration
        // the metadata update path allows today.
        _fixture.UpdateV2ResourceMetadata(
            WebAppFixture.TestLayerId,
            temporal: new MetadataV2ObjectTemporal { StartTimeField = "name" });
        return Task.CompletedTask;
    }

    private Task ClearLayerTemporalAsync()
    {
        _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearTemporal: true);
        return Task.CompletedTask;
    }
}
