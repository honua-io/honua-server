// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class Wfs20EndpointsTests : IClassFixture<Wfs20EndpointsTests.Fixture>
{
    private readonly WebAppFixture _fixture;
    private readonly Fixture _classFixture;

    public Wfs20EndpointsTests(Fixture fixture)
    {
        _fixture = fixture.Application;
        _classFixture = fixture;
    }

    // Read-only cases share one seeded application for this sequential class. Cases that run
    // transactions, manage stored queries, or write features or metadata start their own.
    // Managed stored queries are process-wide, so no case may assert an exact stored-query count.
    public sealed class Fixture : IAsyncLifetime
    {
        private WebAppFixture? _geometryApplication;
        private Task? _geometryInitialization;

        public WebAppFixture Application { get; } = CreateApplication();

        public Task InitializeAsync() => Application.InitializeAsync();

        public async Task<WebAppFixture> GetGeometryApplicationAsync()
        {
            _geometryApplication ??= new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
                .ReplaceService<IMetadataV2GraphProvider>(BuildGeometryFromTypeMetadataProvider())
                .ShareSchemaWith(Application);
            await (_geometryInitialization ??= _geometryApplication.InitializeAsync());
            return _geometryApplication;
        }

        public async Task DisposeAsync()
        {
            try
            {
                if (_geometryApplication is not null)
                {
                    await _geometryApplication.DisposeAsync();
                }
            }
            finally
            {
                await Application.DisposeAsync();
            }
        }
    }

    private static WebAppFixture CreateApplication() =>
        new WebAppFixture().WithTestLicense(HonuaEdition.Community);

    private static async Task<WebAppFixture> StartIsolatedApplicationAsync()
    {
        var application = CreateApplication();
        try
        {
            await application.InitializeAsync();
            return application;
        }
        catch
        {
            await application.DisposeAsync();
            throw;
        }
    }

    private static async Task<string> GetTestLayerFeatureByIdAsync(WebAppFixture application, long featureId)
    {
        var response = await application.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=pub-layer-0&RESOURCEID=pub-layer-0.{featureId}");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }
}
