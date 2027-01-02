// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security;
using Microsoft.Extensions.Configuration;

namespace Honua.FileStorage;

// Uploads, attachments and exports kept under a temporary directory vanish when the server or its container
// restarts, while the database keeps pointing at them. Only Development and Test may store files there.
internal static class LocalStorageDurability
{
    private static readonly string[] TemporaryRoots = ["/tmp", "/var/tmp", "/dev/shm"];

    public static string DefaultBasePath => PrivateTempFile.UserDirectoryPath("honua-storage");

    public static string ResolveEffectiveBasePath(IConfiguration configuration)
        => ResolveEffectiveBasePath(configuration.GetValue<string>("FileStorage:LocalStorage:BasePath"));

    public static string ResolveEffectiveBasePath(string? configuredBasePath)
        => string.IsNullOrWhiteSpace(configuredBasePath)
            ? DefaultBasePath
            : configuredBasePath;

    public static bool IsTemporary(string basePath)
    {
        var path = WithTrailingSeparator(Path.GetFullPath(basePath));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return TemporaryRoots.Append(Path.GetTempPath())
            .Select(root => WithTrailingSeparator(Path.GetFullPath(root)))
            .Any(root => path.StartsWith(root, comparison));
    }

    public static string TemporaryPathRefusal(string basePath)
        => $"FileStorage:LocalStorage:BasePath '{basePath}' is a temporary directory, so uploads, attachments and "
            + "exports would be lost when the server or its container restarts. Set FileStorage__LocalStorage__BasePath "
            + "to a lasting path on a mounted volume (the server image provides /var/lib/honua/storage), or set "
            + "FileStorage__Provider to AwsS3 or AzureBlob.";

    private static string WithTrailingSeparator(string path)
        => Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
}
