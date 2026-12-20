// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.StagedUploads;

// The S3 emulator proves the S3 provider keeps the Local contract. Behaviour the emulator does not
// implement faithfully is qualified against real S3 by the certification lane instead.
[Collection("Emulators")]
[Trait("Category", "Emulator")]
[Trait("Tier", Tiers.Slow)]
public sealed class S3StagedUploadProcessingTests(PostgresFixture fixture) : StagedUploadProcessingTests(fixture), IDisposable
{
    private readonly S3EmulatorStagedStorage _storage = new();

    public void Dispose() => _storage.Dispose();

    protected override IStagedContentStore NewContentStore() => _storage.NewStore(new StagedUploadOptions { PartBytes = 4 });

    protected override Task<IReadOnlyList<string>> StorageKeysAsync(string namePrefix) => _storage.StorageKeysAsync(namePrefix);

    protected override Task LosePartAsync(int partNumber) => _storage.DeleteAsync($"part-{partNumber}.");

    protected override Task PrepareStorageAsync() => _storage.EnsureBucketAsync();

    protected override Task RemoveStorageAsync() => _storage.RemoveEverythingAsync();
}
