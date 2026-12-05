// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Amazon;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Amazon.Runtime;
using Honua.ControlPlane.Security;

namespace Honua.Aws.Security;

internal sealed class AwsKmsWrappingKey(IAmazonKeyManagementService client, string keyArn) : IManagedWrappingKey, IDisposable
{
    public static IManagedWrappingKey Create(string keyArn)
    {
        var region = keyArn.Split(':')[3];
        return new AwsKmsWrappingKey(new AmazonKeyManagementServiceClient(new AmazonKeyManagementServiceConfig
        {
            RegionEndpoint = RegionEndpoint.GetBySystemName(region),
            MaxErrorRetry = 2,
            Timeout = TimeSpan.FromSeconds(10)
        }), keyArn);
    }

    public async Task<byte[]> WrapAsync(byte[] plaintext, string purpose, string? connectionId, CancellationToken cancellationToken)
    {
        using var input = new MemoryStream(plaintext, writable: false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var response = await client.EncryptAsync(new EncryptRequest
            {
                KeyId = keyArn,
                Plaintext = input,
                EncryptionContext = GetContext(purpose, connectionId)
            }, timeout.Token).ConfigureAwait(false);
            using var ciphertext = response.CiphertextBlob;
            return ciphertext.ToArray();
        }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new CryptographicException("AWS KMS could not wrap a data key.");
        }
    }

    public async Task<byte[]> UnwrapAsync(byte[] ciphertext, string purpose, string? connectionId, CancellationToken cancellationToken)
    {
        using var input = new MemoryStream(ciphertext, writable: false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var response = await client.DecryptAsync(new DecryptRequest
            {
                KeyId = keyArn,
                CiphertextBlob = input,
                EncryptionContext = GetContext(purpose, connectionId)
            }, timeout.Token).ConfigureAwait(false);
            using var plaintext = response.Plaintext;
            var result = plaintext.ToArray();
            if (plaintext.TryGetBuffer(out var buffer))
            {
                CryptographicOperations.ZeroMemory(buffer.AsSpan());
            }

            return result;
        }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new CryptographicException("AWS KMS could not unwrap a data key.");
        }
    }

    private static Dictionary<string, string> GetContext(string purpose, string? connectionId)
    {
        var context = new Dictionary<string, string>(StringComparer.Ordinal) { ["HonuaPurpose"] = purpose };
        if (connectionId is not null)
        {
            context.Add("ConnectionId", connectionId);
        }

        return context;
    }

    public void Dispose() => client.Dispose();
}
