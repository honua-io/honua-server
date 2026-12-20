// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.FileStorage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static Honua.Tests.Shared.StagedUploadAssertions;

namespace Honua.Server.Tests.Features.StagedUploads;

[Collection("Unit")]
public sealed class LocalStagedContentStoreTests : StagedContentStoreContractTests, IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("honua-staged-store-");
    private readonly RecordingLogger<LocalStagedContentStore> _logger = new();

    public LocalStagedContentStoreTests()
        => Store = new LocalStagedContentStore(Options.Create(new LocalStorageOptions { BasePath = _root.FullName }), _logger);

    protected override IStagedContentStore Store { get; }

    public void Dispose() => _root.Delete(recursive: true);

    [UnitTest]
    public async Task WritePart_FailedSource_LeavesNoFileBehind()
    {
        await ShouldFailAsync(() => WritePartAsync(1, "abc"u8.ToArray(), declaredBytes: 4), StagedUploadFailure.SizeMismatch);

        _root.EnumerateFiles("*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [UnitTest]
    public async Task WritePart_OnUnix_IsReadableByTheOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await WritePartAsync(1, "abcd"u8.ToArray());

        const UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;
        var file = _root.EnumerateFiles("part-*", SearchOption.AllDirectories).Single();
        (file.UnixFileMode & others).Should().Be(UnixFileMode.None);
        (file.Directory!.UnixFileMode & others).Should().Be(UnixFileMode.None);
    }

    [UnitTest]
    public async Task StorageFailure_NeverExposesTheLocalPath()
    {
        var failure = await Assert.ThrowsAsync<StagedUploadException>(() => Store.OpenReadAsync(Guid.NewGuid(), "content.missing"));

        failure.ToString().Should().NotContain(_root.FullName);
        _logger.Messages.Should().ContainSingle().Which.Should().NotContain(_root.Name);
    }

    [UnitTest]
    public async Task StorageKey_ThatEscapesTheSession_IsRefused()
    {
        foreach (var key in new[] { "../other/content", "/etc/hostname", "..", string.Empty })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => Store.OpenReadAsync(Guid.NewGuid(), key));
        }
    }
}

internal sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();

    public IReadOnlyCollection<string> Messages => _messages;

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => _messages.Enqueue($"{formatter(state, exception)} {exception}");
}
