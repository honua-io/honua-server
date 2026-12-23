// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.StagedUploads;

// Allocation is counted for the whole process, so this shares the collection that runs alone.
[Collection(nameof(StagedUploadMemoryTests))]
public sealed class StagedContentStreamingTests : IDisposable
{
    private const int PartBytes = 32 * 1024 * 1024;
    private const long MaxAllocatedBytes = PartBytes / 4;
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("honua-staged-streaming-");
    private readonly LocalStagedContentStore _store;

    public StagedContentStreamingTests()
        => _store = new LocalStagedContentStore(
            Options.Create(new LocalStorageOptions { BasePath = _root.FullName }), NullLogger<LocalStagedContentStore>.Instance);

    public void Dispose() => _root.Delete(recursive: true);

    [UnitTest]
    public async Task WritePartAndAssemble_LargeContent_NeverHoldAWholePart()
    {
        using var source = new MemoryStream(new byte[PartBytes]);
        var beforePart = GC.GetTotalAllocatedBytes(precise: true);
        var written = await _store.WritePartAsync(_sessionId, new StagedPartContent(1, PartBytes, source));
        var partAllocation = GC.GetTotalAllocatedBytes(precise: true) - beforePart;
        var part = new StagedUploadPart { Number = 1, SizeBytes = written.SizeBytes, Sha256 = written.Sha256, StorageKey = written.StorageKey };

        var beforeAssembly = GC.GetTotalAllocatedBytes(precise: true);
        var assembled = await _store.AssembleAsync(_sessionId, [part, part with { Number = 2 }]);
        var assemblyAllocation = GC.GetTotalAllocatedBytes(precise: true) - beforeAssembly;

        assembled.SizeBytes.Should().Be(2L * PartBytes);
        partAllocation.Should().BeLessThan(MaxAllocatedBytes);
        assemblyAllocation.Should().BeLessThan(MaxAllocatedBytes);
    }
}
