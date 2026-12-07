// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Domain;

public static class CloudStorageProviderSetting
{
    public const string ConfigurationKey = "FileStorage:Provider";

    public const string EnvironmentVariable = "HONUA_STORAGE_PROVIDER";

    public static CloudStorageProvider Parse(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return CloudStorageProvider.Local;
        }

        foreach (var provider in Enum.GetValues<CloudStorageProvider>())
        {
            if (string.Equals(provider.ToString(), configured.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return provider;
            }
        }

        throw new InvalidOperationException(
            $"{ConfigurationKey} '{configured}' is not a storage provider. Use one of: "
            + string.Join(", ", Enum.GetNames<CloudStorageProvider>()) + ".");
    }
}
