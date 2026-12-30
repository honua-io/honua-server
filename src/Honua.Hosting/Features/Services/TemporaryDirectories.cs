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
        => [.. FaultsOf(TempPathSetting, () => PrivateTempFile.CreateDirectory(tempPath)),
            .. FaultsOf(StorageSetting, () => PrivateTempFile.CreateOrClaimDirectory(storageDirectory))];

    private static IEnumerable<Fault> FaultsOf(string setting, Func<DirectoryInfo> prepare)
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
