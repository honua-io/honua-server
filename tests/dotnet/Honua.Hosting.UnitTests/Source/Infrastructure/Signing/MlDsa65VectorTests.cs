// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Infrastructure.Signing;
using Honua.TestKit.Attributes;

namespace Honua.Hosting.UnitTests.Infrastructure.Signing;

public sealed class MlDsa65VectorTests
{
    private static readonly List<Fips204Vector> Vectors = LoadVectors();

    public static TheoryData<string> VectorIds()
    {
        var data = new TheoryData<string>();
        foreach (var vector in Vectors)
        {
            data.Add(vector.Id);
        }

        return data;
    }

    [UnitTheory]
    [MemberData(nameof(VectorIds))]
    public void Verify_ValidDeterministicFips204Vector_ReturnsTrue(string vectorId)
    {
        var vector = FindVector(vectorId);
        var publicKey = Convert.FromBase64String(vector.PublicKeyBase64);
        var signature = Convert.FromBase64String(vector.SignatureBase64);
        var message = Encoding.UTF8.GetBytes(vector.MessageUtf8);

        Assert.Equal(MlDsa65.PublicKeySize, publicKey.Length);
        Assert.Equal(MlDsa65.SignatureSize, signature.Length);
        Assert.True(MlDsa65.Verify(publicKey, message, signature));
    }

    [UnitTest]
    public void Verify_TamperedMessage_ReturnsFalse()
    {
        var vector = Vectors[0];
        var publicKey = Convert.FromBase64String(vector.PublicKeyBase64);
        var signature = Convert.FromBase64String(vector.SignatureBase64);
        var tamperedMessage = Encoding.UTF8.GetBytes(vector.MessageUtf8 + "!");

        Assert.False(MlDsa65.Verify(publicKey, tamperedMessage, signature));
    }

    [UnitTest]
    public void Verify_TamperedSignature_ReturnsFalse()
    {
        var vector = Vectors[0];
        var publicKey = Convert.FromBase64String(vector.PublicKeyBase64);
        var signature = Convert.FromBase64String(vector.SignatureBase64);
        signature[0] ^= 1;
        var message = Encoding.UTF8.GetBytes(vector.MessageUtf8);

        Assert.False(MlDsa65.Verify(publicKey, message, signature));
    }

    [UnitTest]
    public void Verify_TamperedPublicKey_ReturnsFalse()
    {
        var vector = Vectors[0];
        var publicKey = Convert.FromBase64String(vector.PublicKeyBase64);
        publicKey[0] ^= 1;
        var signature = Convert.FromBase64String(vector.SignatureBase64);
        var message = Encoding.UTF8.GetBytes(vector.MessageUtf8);

        Assert.False(MlDsa65.Verify(publicKey, message, signature));
    }

    [UnitTest]
    public void Verify_SwappedVectorSignature_ReturnsFalse()
    {
        var first = Vectors[0];
        var second = Vectors[2];
        var publicKey = Convert.FromBase64String(first.PublicKeyBase64);
        var otherSignature = Convert.FromBase64String(second.SignatureBase64);
        var message = Encoding.UTF8.GetBytes(first.MessageUtf8);

        Assert.False(MlDsa65.Verify(publicKey, message, otherSignature));
    }

    [UnitTest]
    public void Verify_WrongKeyOrSignatureLength_ReturnsFalse()
    {
        var vector = Vectors[0];
        var publicKey = Convert.FromBase64String(vector.PublicKeyBase64);
        var signature = Convert.FromBase64String(vector.SignatureBase64);
        var message = Encoding.UTF8.GetBytes(vector.MessageUtf8);

        Assert.False(MlDsa65.Verify(publicKey.AsSpan(0, MlDsa65.PublicKeySize - 1), message, signature));
        Assert.False(MlDsa65.Verify(publicKey, message, signature.AsSpan(0, MlDsa65.SignatureSize - 1)));
    }

    private static Fips204Vector FindVector(string vectorId)
    {
        foreach (var vector in Vectors)
        {
            if (string.Equals(vector.Id, vectorId, StringComparison.Ordinal))
            {
                return vector;
            }
        }

        throw new InvalidOperationException($"Unknown FIPS 204 test vector '{vectorId}'.");
    }

    private static List<Fips204Vector> LoadVectors()
    {
        var path = Path.Join(
            AppContext.BaseDirectory,
            "Source",
            "Infrastructure",
            "Signing",
            "fips204-mldsa65-vectors.v1.json");
        var json = File.ReadAllText(path);
        var vectors = JsonSerializer.Deserialize(json, MlDsa65VectorJsonContext.Default.ListFips204Vector);
        return vectors ?? throw new InvalidOperationException("FIPS 204 test vectors failed to deserialize.");
    }

    internal sealed record Fips204Vector
    {
        [JsonPropertyName("id")]
        public required string Id { get; init; }

        [JsonPropertyName("messageUtf8")]
        public required string MessageUtf8 { get; init; }

        [JsonPropertyName("publicKeyBase64")]
        public required string PublicKeyBase64 { get; init; }

        [JsonPropertyName("signatureBase64")]
        public required string SignatureBase64 { get; init; }
    }
}

[JsonSerializable(typeof(List<MlDsa65VectorTests.Fips204Vector>))]
internal sealed partial class MlDsa65VectorJsonContext : JsonSerializerContext
{
}
