// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed class Wfs20RefusedStoredQueriesTestsFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro)
        .ReplaceService<IFieldMaskSource>(new RefusingFieldMaskSource());

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();

    private sealed class RefusingFieldMaskSource : IFieldMaskSource
    {
        public Task<ImmutableArray<string>> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
            => Task.FromException<ImmutableArray<string>>(new ResourceAccessDeniedException());
    }
}

[Collection("Database")]
[Protocol(TestProtocols.Wfs20)]
[Operation(Operations.Metadata)]
public sealed class Wfs20RefusedStoredQueriesTests(Wfs20RefusedStoredQueriesTestsFixture fixture)
    : IClassFixture<Wfs20RefusedStoredQueriesTestsFixture>
{
    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "ListStoredQueries")]
    public async Task ListStoredQueries_RefusedByFieldMask_OmitsRefusedFeatureType()
    {
        using var response = await fixture.App.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=ListStoredQueries&VERSION=2.0.0");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain("ListStoredQueriesResponse");
        body.Should().NotContain("Test_Layer");
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeStoredQueries")]
    public async Task DescribeStoredQueries_RefusedByFieldMask_OmitsRefusedFeatureType()
    {
        using var response = await fixture.App.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=DescribeStoredQueries&VERSION=2.0.0");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain("DescribeStoredQueriesResponse");
        body.Should().NotContain("Test_Layer");
    }
}
