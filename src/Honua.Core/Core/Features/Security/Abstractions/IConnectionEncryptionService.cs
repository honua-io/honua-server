// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Domain;

namespace Honua.Core.Features.Security.Abstractions;

public interface IConnectionEncryptionService
{
    Task<byte[]> EncryptConnectionStringAsync(Guid connectionId, string connectionString);

    Task<string> DecryptConnectionStringAsync(Guid connectionId, byte[] encryptedData, int keyVersion);

    Task<int> GetCurrentKeyVersionAsync();

    Task<bool> ValidateEncryptionAsync();

    Task<int> RotateKeyAsync();
}

// Resolves encrypted credentials for an already authorized source-bound read.
internal interface IBoundReadConnectionDecryptor
{
    Task<string> DecryptForBoundReadAsync(DataConnection connection);
}
