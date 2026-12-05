// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Honua.Infrastructure.Signing;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Nist;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto.Digests;

namespace Honua.Ai.Signing;

internal interface IManagedMlDsaSigningKey
{
    Task<byte[]> GetPublicKeyAsync(CancellationToken cancellationToken);

    Task<byte[]> SignAsync(byte[] publicKey, ReadOnlyMemory<byte> message, CancellationToken cancellationToken);
}

internal sealed class AwsKmsMlDsaSigningKey : IManagedMlDsaSigningKey, IDisposable
{
    private readonly string _keyArn;
    private readonly IAmazonKeyManagementService _client;

    internal AwsKmsMlDsaSigningKey(string keyArn, IAmazonKeyManagementService client)
    {
        _keyArn = keyArn;
        _client = client;
    }

    private AwsKmsMlDsaSigningKey(string keyArn, RegionEndpoint region)
    {
        _keyArn = keyArn;
        _client = new AmazonKeyManagementServiceClient(region);
    }

    internal static bool IsKeyArn(string value)
    {
        var parts = value.Split(':');
        return parts.Length == 6
            && parts[0] == "arn"
            && parts[1].StartsWith("aws", StringComparison.Ordinal)
            && parts[2] == "kms"
            && parts[3].Length > 0
            && parts[4].Length == 12
            && parts[4].All(char.IsAsciiDigit)
            && parts[5].StartsWith("key/", StringComparison.Ordinal)
            && parts[5].Length > "key/".Length
            && value.All(static character => char.IsAsciiLetterOrDigit(character) || character is ':' or '-' or '/');
    }

    internal static AwsKmsMlDsaSigningKey Create(string keyArn)
    {
        if (!IsKeyArn(keyArn))
        {
            throw new ArgumentException("An immutable AWS KMS key ARN is required.", nameof(keyArn));
        }

        var region = RegionEndpoint.GetBySystemName(keyArn.Split(':')[3]);
        return new AwsKmsMlDsaSigningKey(keyArn, region);
    }

    public async Task<byte[]> GetPublicKeyAsync(CancellationToken cancellationToken)
    {
        var response = await _client.GetPublicKeyAsync(new GetPublicKeyRequest { KeyId = _keyArn }, cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(response.KeyId, _keyArn, StringComparison.Ordinal)
            || response.KeySpec != KeySpec.ML_DSA_65
            || response.KeyUsage != KeyUsageType.SIGN_VERIFY
            || response.SigningAlgorithms?.Contains(SigningAlgorithmSpec.ML_DSA_SHAKE_256) != true
            || response.PublicKey is null)
        {
            throw new InvalidOperationException("The managed signing key must be an ML-DSA-65 signing key.");
        }

        var info = SubjectPublicKeyInfo.GetInstance(Asn1Object.FromByteArray(response.PublicKey.ToArray()));
        var publicKey = info.PublicKey.GetOctets();
        if (!info.Algorithm.Algorithm.Equals(NistObjectIdentifiers.id_ml_dsa_65)
            || info.Algorithm.Parameters is not null
            || publicKey.Length != MlDsa65.PublicKeySize)
        {
            throw new InvalidOperationException("The managed signing key returned an invalid public key.");
        }

        return publicKey;
    }

    public async Task<byte[]> SignAsync(byte[] publicKey, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        using var input = new MemoryStream(ComputeExternalMu(publicKey, message.Span), writable: false);
        var response = await _client.SignAsync(new SignRequest
        {
            KeyId = _keyArn,
            SigningAlgorithm = SigningAlgorithmSpec.ML_DSA_SHAKE_256,
            MessageType = MessageType.EXTERNAL_MU,
            Message = input
        }, cancellationToken).ConfigureAwait(false);
        var signature = response.Signature?.ToArray();
        if (!string.Equals(response.KeyId, _keyArn, StringComparison.Ordinal)
            || response.SigningAlgorithm != SigningAlgorithmSpec.ML_DSA_SHAKE_256
            || signature is null
            || !MlDsa65.Verify(publicKey, message.Span, signature))
        {
            throw new InvalidOperationException("The managed signing key returned an invalid signature.");
        }

        return signature;
    }

    // FIPS 204 pure ML-DSA with an empty context. KMS accepts the 64-byte representative
    // even when the canonical message is larger than the KMS raw message limit.
    internal static byte[] ComputeExternalMu(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message)
    {
        Span<byte> keyDigest = stackalloc byte[64];
        var digest = new ShakeDigest(256);
        digest.BlockUpdate(publicKey);
        digest.OutputFinal(keyDigest);
        digest.BlockUpdate(keyDigest);
        digest.BlockUpdate([0, 0]);
        digest.BlockUpdate(message);
        var representative = new byte[64];
        digest.OutputFinal(representative);
        return representative;
    }

    public void Dispose() => _client.Dispose();
}
