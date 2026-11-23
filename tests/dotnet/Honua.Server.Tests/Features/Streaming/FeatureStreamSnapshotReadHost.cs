// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Streaming;

/// <summary>
/// Shares a host for read-only snapshot requests in the serial Database collection.
/// </summary>
public sealed class FeatureStreamSnapshotReadHost : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture()
        .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro));
    private Task? _start;

    public Task InitializeAsync() => Task.CompletedTask;

    internal async Task<HttpClient> CreateClientAsync()
    {
        await (_start ??= StartAsync());
        return _fixture.CreateAdminClient();
    }

    private async Task StartAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Update", "Delete"]);
    }

    public Task DisposeAsync() => _start is null ? Task.CompletedTask : _fixture.DisposeAsync();
}
