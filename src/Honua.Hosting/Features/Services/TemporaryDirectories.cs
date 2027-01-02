// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Services;

internal static partial class TemporaryDirectories
{
    internal const string TempPathSetting = "TMPDIR";
    internal const string StorageSetting = "TemporaryFiles:StorageDirectory";

    private const int ProbeBytes = 4096;

    internal readonly record struct Fault(string Setting, Exception Exception);

    // A directory that cannot be used stops only the requests that need it, so the server still starts.
    public static void PrepareAtStartup(IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<TemporaryFileOptions>>().Value;
        var logger = services.GetRequiredService<ILogger<TemporaryFileOptions>>();
        foreach (var fault in Prepare(Path.GetTempPath(), options.StorageDirectory))
        {
            DirectoryNotUsable(logger, fault.Setting, fault.Exception);
        }
    }

    public static IReadOnlyList<Fault> Prepare(string tempPath, string storageDirectory)
        => Prepare(tempPath, storageDirectory, WriteProbeFile);

    internal static IReadOnlyList<Fault> Prepare(string tempPath, string storageDirectory, Action<string> writeProbe)
        => [.. FaultsOf(TempPathSetting, () => writeProbe(PrivateTempFile.CreateDirectory(tempPath).FullName)),
            .. FaultsOf(StorageSetting, () => writeProbe(PrivateTempFile.CreateOrClaimDirectory(storageDirectory).FullName))];

    // An existing directory can be read-only or full, which only a write shows.
    private static void WriteProbeFile(string directory)
    {
        using var probe = PrivateTempFile.Create(
            Path.Join(directory, $"honua-probe-{Guid.NewGuid():N}"), FileOptions.DeleteOnClose, bufferSize: 0);
        probe.Write(new byte[ProbeBytes]);
    }

    private static IEnumerable<Fault> FaultsOf(string setting, Action prepare)
    {
        try
        {
            prepare();
            return [];
        }
        catch (Exception exception) when (exception
            is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return [new(setting, exception)];
        }
    }

    [LoggerMessage(
        EventId = 8905,
        Level = LogLevel.Error,
        Message = "The directory in {Setting} cannot be used. Uploads and exports that need it fail until it is fixed")]
    private static partial void DirectoryNotUsable(ILogger logger, string setting, Exception exception);
}
