// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.FileStorage;
using Honua.TestKit;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.StagedUploads;

[Collection("Emulators")]
[Trait("Category", "Emulator")]
[Trait("Tier", Tiers.Slow)]
public sealed class S3StagedUploadRestartTests : StagedUploadRestartTests, IDisposable
{
    private readonly S3EmulatorStagedStorage _storage = new();

    public void Dispose() => _storage.Dispose();

    protected override WebAppFixture UseStorage(WebAppFixture host) => host.ConfigureServices(services =>
    {
        services.RemoveAll<IStagedContentStore>();
        services.AddSingleton<IStagedContentStore>(provider => _storage.NewStore(
            provider.GetRequiredService<IOptions<StagedUploadOptions>>().Value,
            provider.GetRequiredService<ILogger<AwsS3StagedContentStore>>()));
    });

    protected override IReadOnlyList<string> LocationMarkers(IServiceProvider services) => _storage.LocationMarkers;

    protected override Task PrepareStorageAsync() => _storage.EnsureBucketAsync();

    protected override Task RemoveStorageAsync() => _storage.RemoveEverythingAsync();
}
