// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.StagedUploads;

[Collection("Database")]
public sealed class LocalStagedUploadRestartTests : StagedUploadRestartTests
{
    protected override WebAppFixture UseStorage(WebAppFixture host) => host;

    protected override IReadOnlyList<string> LocationMarkers(IServiceProvider services)
        => [services.GetRequiredService<IOptions<LocalStorageOptions>>().Value.ResolveBasePath()];

    protected override Task PrepareStorageAsync() => Task.CompletedTask;

    protected override Task RemoveStorageAsync() => Task.CompletedTask;
}
