// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Import.TileCachePackage;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Import.UnitTests;

public sealed class TileCachePackageImportJobExecutorTests
{
    [UnitTest]
    public void IsPermanentPackageFailure_TransientIoException_ReturnsFalse()
    {
        TileCachePackageImportJobExecutor.IsPermanentPackageFailure(new IOException("storage reset"))
            .Should().BeFalse();
        TileCachePackageImportJobExecutor.IsPermanentPackageFailure(new EndOfStreamException("truncated"))
            .Should().BeTrue();
        TileCachePackageImportJobExecutor.IsPermanentPackageFailure(new InvalidDataException("corrupt"))
            .Should().BeTrue();
    }

    [UnitTest]
    public async Task StagePackageAsync_StorageIoException_PropagatesWithoutDeletingStagedFile()
    {
        var (storage, proxy) = DownloadProxy.Create(new IOException("transient network error"));
        var services = new ServiceCollection().AddSingleton(storage).BuildServiceProvider();
        var tempPath = Path.Join(Path.GetTempPath(), $"honua-tpk-test-{Guid.NewGuid():N}.tmp");
        try
        {
            var staging = CreateStaging(services, "job-1", tempPath);
            var act = () => TileCachePackageImportJobExecutor.StagePackageAsync(staging, CancellationToken.None);

            await act.Should().ThrowAsync<IOException>();
            proxy.DeleteCalls.Should().Be(0);
        }
        finally
        {
            DeleteIfExists(tempPath);
        }
    }

    [UnitTest]
    public async Task StagePackageAsync_MissingStagedPackage_ReturnsFailureMessage()
    {
        var (storage, _) = DownloadProxy.Create(downloadException: null);
        var services = new ServiceCollection().AddSingleton(storage).BuildServiceProvider();
        var tempPath = Path.Join(Path.GetTempPath(), $"honua-tpk-test-{Guid.NewGuid():N}.tmp");
        try
        {
            var staging = CreateStaging(services, "job-2", tempPath);

            var failure = await TileCachePackageImportJobExecutor.StagePackageAsync(staging, CancellationToken.None);

            failure.Should().Be("The staged package is no longer available.");
        }
        finally
        {
            DeleteIfExists(tempPath);
        }
    }

    private static TileCachePackageImportJobExecutor.PackageStaging CreateStaging(
        IServiceProvider services,
        string jobId,
        string tempPath)
        => new(
            services,
            new TileCachePackageImportJobRequest
            {
                JobId = jobId,
                PackageFileId = $"staged-{jobId}",
                FileName = "sample.tpkx",
                TilesetId = "tileset-1",
            },
            tempPath);

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

#pragma warning disable CA1852 // DispatchProxy subclasses this proxy type at runtime.
    private class DownloadProxy : DispatchProxy
#pragma warning restore CA1852
    {
        private IOException? _downloadException;

        public int DeleteCalls { get; private set; }

        public static (ICloudFileStorage Storage, DownloadProxy Proxy) Create(IOException? downloadException)
        {
            var instance = Create<ICloudFileStorage, DownloadProxy>();
            var proxy = (DownloadProxy)(object)instance;
            proxy._downloadException = downloadException;
            return (instance, proxy);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(ICloudFileStorage.DownloadAsync))
            {
                return _downloadException is not null
                    ? Task.FromException<Stream?>(_downloadException)
                    : Task.FromResult<Stream?>(null);
            }

            if (targetMethod?.Name == nameof(ICloudFileStorage.DeleteAsync))
            {
                DeleteCalls++;
                return Task.FromResult(true);
            }

            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
