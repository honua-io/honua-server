// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.FileStorage;
using Honua.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.StagedUploads;

[Collection("Database")]
public sealed class LocalStagedUploadProcessingTests(PostgresFixture fixture) : StagedUploadProcessingTests(fixture)
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("honua-staged-processing-");

    protected override IStagedContentStore NewContentStore() => new LocalStagedContentStore(
        Options.Create(new LocalStorageOptions { BasePath = _root.FullName }), NullLogger<LocalStagedContentStore>.Instance);

    protected override Task<IReadOnlyList<string>> StorageKeysAsync(string namePrefix)
        => Task.FromResult<IReadOnlyList<string>>(
            [.. _root.EnumerateFiles($"{namePrefix}*", SearchOption.AllDirectories).Select(file => file.Name)]);

    protected override Task LosePartAsync(int partNumber)
    {
        _root.EnumerateFiles($"part-{partNumber}.*", SearchOption.AllDirectories).Single().Delete();
        return Task.CompletedTask;
    }

    protected override Task PrepareStorageAsync() => Task.CompletedTask;

    protected override Task RemoveStorageAsync()
    {
        _root.Delete(recursive: true);
        return Task.CompletedTask;
    }
}
