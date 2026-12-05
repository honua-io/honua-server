// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text.Json;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using FluentAssertions;
using Honua.Ai.Signing;
using Honua.Ai.StudioAiProxy;
using Honua.Ai.StudioAiProxy.Domain;
using Honua.Tests.Signing;
using Microsoft.Extensions.Options;
using NSubstitute;
using Org.BouncyCastle.Asn1.Nist;
using Org.BouncyCastle.Asn1.X509;

namespace Honua.Server.Tests.Features.StudioAi;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class StudioAiTranscriptSignerTests
{
    [Fact]
    public void Canonicalize_UsesOrdinalObjectOrderAndRejectsDuplicateKeys()
    {
        var canonical = StudioAiTranscriptSigner.Canonicalize(
            """{"z":1,"nested":{"b":2,"a":1},"array":[{"d":4,"c":3}]}"""u8);

        System.Text.Encoding.UTF8.GetString(canonical).Should().Be(
            """{"array":[{"c":3,"d":4}],"nested":{"a":1,"b":2},"z":1}""");
        var duplicate = () => StudioAiTranscriptSigner.Canonicalize("""{"a":1,"a":2}"""u8);
        duplicate.Should().Throw<JsonException>().WithMessage("*Duplicate JSON property*");
    }

    [Fact]
    public void Canonicalize_EscapedStringsAndNumericForms_ProduceIdenticalBytes()
    {
        var first = StudioAiTranscriptSigner.Canonicalize("{\"text\":\"caf\\u00e9\",\"number\":1.0}"u8);
        var second = StudioAiTranscriptSigner.Canonicalize("{\"number\":1e0,\"text\":\"café\"}"u8);

        first.Should().Equal(second);
        System.Text.Encoding.UTF8.GetString(first).Should().Be("{\"number\":1,\"text\":\"caf\\u00E9\"}");
    }

    [Fact]
    public void Canonicalize_ArbitraryPrecisionNumbers_RemainDistinctAndLossless()
    {
        var tiny = StudioAiTranscriptSigner.Canonicalize("{\"number\":1e-400}"u8);
        var zero = StudioAiTranscriptSigner.Canonicalize("{\"number\":0}"u8);
        var large = StudioAiTranscriptSigner.Canonicalize("{\"number\":123456789012345678901234567890123456789}"u8);
        var adjacent = StudioAiTranscriptSigner.Canonicalize("{\"number\":123456789012345678901234567890123456788}"u8);

        System.Text.Encoding.UTF8.GetString(tiny).Should().Be("{\"number\":1e-400}");
        tiny.Should().NotEqual(zero);
        large.Should().NotEqual(adjacent);
    }

    [Fact]
    public async Task Sign_UsesResolvedThrowawayKey_AndBindsEveryCertificationIdentity()
    {
        var signer = CreateSigner(new LocalMlDsaSigningKey());
        var key = await signer.ResolveKeyAsync(CancellationToken.None);

        key.Should().NotBeNull();
        var signed = (await signer.SignAsync(key!, Transcript(Request(), Events()), CancellationToken.None))!;
        var canonical = Convert.FromBase64String(signed.CanonicalTranscript);
        using var envelope = JsonDocument.Parse(canonical);
        var root = envelope.RootElement;
        root.GetProperty("candidateId").GetString().Should().Be("candidate-7");
        root.GetProperty("tenantId").GetString().Should().Be("tenant-7");
        root.GetProperty("releaseId").GetString().Should().Be("release-9");
        root.GetProperty("endpointIdentity").GetString().Should().Be("honua.example/api/v1/studio/ai/chat");
        root.GetProperty("actionId").GetString().Should().Be("compose-map");
        root.GetProperty("runNonce").GetString().Should().Be("run-nonce-unique");
        root.GetProperty("requestedBy").GetString().Should().Be("apikey:api-key:00000000-0000-0000-0000-000000000007");
        root.GetProperty("provider").GetString().Should().Be("provider-a");
        root.GetProperty("model").GetString().Should().Be("model-v1");
        signed.TranscriptDigest.Should().Be(Convert.ToHexStringLower(SHA256.HashData(canonical)));

        LocalMlDsaSigningKey.Verify(key!.PublicKey, canonical, Convert.FromBase64String(signed.Signature)).Should().BeTrue();
        canonical[^2] ^= 1;
        LocalMlDsaSigningKey.Verify(key.PublicKey, canonical, Convert.FromBase64String(signed.Signature)).Should().BeFalse(
            "post-signature mutation must invalidate the detached signature");
    }

    [Fact]
    public async Task ManagedSigning_LargeTranscriptUsesExternalMuAndVerifiesWithPublicKey()
    {
        var local = new LocalMlDsaSigningKey();
        var publicKey = local.PublicKey;
        var message = RandomNumberGenerator.GetBytes(8192);
        var expectedSignature = await local.SignAsync(publicKey, message, CancellationToken.None);
        var expectedMuInput = new byte[66 + message.Length];
        Shake256.HashData(publicKey, expectedMuInput.AsSpan(0, 64));
        message.CopyTo(expectedMuInput.AsSpan(66));
        var expectedMu = Shake256.HashData(expectedMuInput, 64);
        var keyInfo = new SubjectPublicKeyInfo(new AlgorithmIdentifier(NistObjectIdentifiers.id_ml_dsa_65), publicKey);
        using var keyData = new MemoryStream(keyInfo.GetDerEncoded());
        using var signatureData = new MemoryStream(expectedSignature);

        var client = Substitute.For<IAmazonKeyManagementService>();
        ConfigureKmsPublicKey(client, keyData);
        ConfigureKmsSignature(client, expectedMu, signatureData);

        using var managed = new AwsKmsMlDsaSigningKey(LocalMlDsaSigningKey.KeyArn, client);
        var managedPublicKey = await managed.GetPublicKeyAsync(CancellationToken.None);
        managedPublicKey.Should().Equal(publicKey);
        var result = await managed.SignAsync(managedPublicKey, message, CancellationToken.None);
        result.Should().Equal(expectedSignature);

        client.SignAsync(Arg.Any<SignRequest>(), Arg.Any<CancellationToken>()).Returns(new SignResponse
        {
            KeyId = LocalMlDsaSigningKey.KeyArn,
            SigningAlgorithm = SigningAlgorithmSpec.ML_DSA_SHAKE_256,
            Signature = null
        });
        var signWithoutSignature = () => managed.SignAsync(managedPublicKey, message, CancellationToken.None);
        await signWithoutSignature.Should().ThrowAsync<InvalidOperationException>();
    }

    private static void ConfigureKmsPublicKey(IAmazonKeyManagementService client, MemoryStream keyData)
    {
        client.GetPublicKeyAsync(Arg.Is<GetPublicKeyRequest>(request => request.KeyId == LocalMlDsaSigningKey.KeyArn),
            Arg.Any<CancellationToken>()).Returns(new GetPublicKeyResponse
            {
                KeyId = LocalMlDsaSigningKey.KeyArn,
                KeySpec = KeySpec.ML_DSA_65,
                KeyUsage = KeyUsageType.SIGN_VERIFY,
                SigningAlgorithms = [SigningAlgorithmSpec.ML_DSA_SHAKE_256],
                PublicKey = keyData
            });
    }

    private static void ConfigureKmsSignature(
        IAmazonKeyManagementService client, byte[] expectedMu, MemoryStream signatureData)
    {
        client.SignAsync(Arg.Any<SignRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var request = call.Arg<SignRequest>();
            request.KeyId.Should().Be(LocalMlDsaSigningKey.KeyArn);
            request.SigningAlgorithm.Should().Be(SigningAlgorithmSpec.ML_DSA_SHAKE_256);
            request.MessageType.Should().Be(MessageType.EXTERNAL_MU);
            request.Message.ToArray().Should().Equal(expectedMu);
            return new SignResponse
            {
                KeyId = LocalMlDsaSigningKey.KeyArn,
                SigningAlgorithm = SigningAlgorithmSpec.ML_DSA_SHAKE_256,
                Signature = signatureData
            };
        });
    }

    [Theory]
    [InlineData("honua_propose_deploy_operation", "targetId")]
    [InlineData("honua_propose_rollback", "targetId")]
    [InlineData("honua_propose_metadata_release", "targetEnvironment")]
    public async Task Sign_GovernedToolTargetDiffersFromCertifiedCandidate_RejectsBeforeSigning(
        string toolName,
        string targetProperty)
    {
        var provider = new LocalMlDsaSigningKey();
        var key = new StudioAiTranscriptSigner.SigningKey("test-key", provider.PublicKey);
        using var arguments = JsonDocument.Parse($$"""{"{{targetProperty}}":"candidate-other"}""");
        var events = new StudioAiChatEvent[]
        {
            new() { Type = StudioAiChatEventType.MessageStart, Model = "model-v1" },
            new() { Type = StudioAiChatEventType.ToolCallStart, ToolCallId = "call-1", ToolName = toolName },
            new()
            {
                Type = StudioAiChatEventType.ToolCallStop,
                ToolCallId = "call-1",
                ToolArguments = arguments.RootElement.Clone()
            },
            new() { Type = StudioAiChatEventType.MessageStop, StopReason = StudioAiStopReason.ToolCall }
        };

        var sign = () => CreateSigner(provider)
            .SignAsync(key, Transcript(Request(), events), CancellationToken.None);

        (await sign.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*does not match the certified candidate*");
    }

    [Fact]
    public async Task Sign_WithoutServerResolvedRequester_RejectsBeforeSigning()
    {
        var provider = new LocalMlDsaSigningKey();
        var key = new StudioAiTranscriptSigner.SigningKey("test-key", provider.PublicKey);
        var certification = Request().Certification!;
        var request = new StudioAiChatRequest
        {
            Certification = new StudioAiTranscriptCertification
            {
                CandidateId = certification.CandidateId,
                TenantId = certification.TenantId,
                ReleaseId = certification.ReleaseId,
                EndpointIdentity = certification.EndpointIdentity,
                ActionId = certification.ActionId,
                RunNonce = certification.RunNonce,
            },
            Messages = Request().Messages,
        };

        var sign = () => CreateSigner(provider)
            .SignAsync(key, Transcript(request, Events()), CancellationToken.None);

        (await sign.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*requesting actor*");
    }

    [Fact]
    public async Task Sign_AcceptedRawRequest_UsesItsCanonicalBytesInsteadOfReserializedDomainShape()
    {
        var signer = CreateSigner(new LocalMlDsaSigningKey());
        var key = await signer.ResolveKeyAsync(CancellationToken.None);
        var raw = "{ \"messages\" : [ { \"content\" : \"caf\\u00e9\", \"role\" : \"user\" } ], \"certification\" : { \"runNonce\" : \"run-nonce-unique\", \"releaseId\" : \"release-9\", \"endpointIdentity\" : \"honua.example/api/v1/studio/ai/chat\", \"candidateId\" : \"candidate-7\", \"actionId\" : \"compose-map\" } }";
        var request = WithAcceptedJson(System.Text.Encoding.UTF8.GetBytes(raw));

        var signed = (await signer.SignAsync(key!, Transcript(request, Events()), CancellationToken.None))!;
        using var envelope = JsonDocument.Parse(Convert.FromBase64String(signed.CanonicalTranscript));
        var signedRequest = envelope.RootElement.GetProperty("request").GetBytesFromBase64();

        signedRequest.Should().Equal(StudioAiTranscriptSigner.Canonicalize(System.Text.Encoding.UTF8.GetBytes(raw)));
    }

    [Fact]
    public async Task ResolveKey_MissingManagedKey_ReturnsNull()
    {
        var signer = CreateSigner(null);

        (await signer.ResolveKeyAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task ResolveKey_ManagedKeyFailure_ReturnsNull()
    {
        var provider = Substitute.For<IManagedMlDsaSigningKey>();
        provider.GetPublicKeyAsync(Arg.Any<CancellationToken>())
            .Returns<Task<byte[]>>(_ => throw new InvalidOperationException("KMS unavailable"));
        var signer = CreateSigner(provider);

        var key = await signer.ResolveKeyAsync(CancellationToken.None);

        key.Should().BeNull("a provider failure must never cause an in-process fallback key to be generated");
    }

    [Fact]
    public async Task GetManifest_PublishesActiveAndOverlapFingerprints_WithoutPrivateMaterial()
    {
        var provider = new LocalMlDsaSigningKey();
        var overlapPublic = new LocalMlDsaSigningKey().PublicKey;
        var options = Options.Create(Configuration());
        options.Value.TranscriptSigning.OverlapKeys.Add(new StudioAiTranscriptVerificationKeyOptions
        {
            KeyId = "previous-2026-07",
            PublicKey = Convert.ToBase64String(overlapPublic),
            NotBefore = DateTimeOffset.Parse("2026-08-15T00:00:00Z", null, System.Globalization.DateTimeStyles.RoundtripKind),
            NotAfter = DateTimeOffset.Parse("2026-09-15T00:00:00Z", null, System.Globalization.DateTimeStyles.RoundtripKind)
        });
        var signer = new StudioAiTranscriptSigner(options, TimeProvider.System, provider);

        var manifest = await signer.GetManifestAsync(CancellationToken.None);

        manifest.Keys.Should().HaveCount(2);
        manifest.Keys.Should().OnlyContain(k => k.Fingerprint.StartsWith("sha256:", StringComparison.Ordinal));
        JsonSerializer.Serialize(manifest).ToLowerInvariant().Should().NotContain("privatekey");
    }

    private static StudioAiTranscriptSigner CreateSigner(IManagedMlDsaSigningKey? provider)
        => new(Options.Create(Configuration()), TimeProvider.System, provider);

    private static StudioAiTranscriptSigner.TranscriptInput Transcript(
        StudioAiChatRequest request, IReadOnlyList<StudioAiChatEvent> events)
        => new()
        {
            Request = request,
            Provider = "provider-a",
            Model = "model-v1",
            Events = events
        };

    private static StudioAiProxyConfiguration Configuration() => new()
    {
        TranscriptSigning = new StudioAiTranscriptSigningOptions
        {
            KeyId = "active-2026-08",
            KeyArn = LocalMlDsaSigningKey.KeyArn
        }
    };

    private static StudioAiChatRequest Request() => new()
    {
        Certification = new StudioAiTranscriptCertification
        {
            CandidateId = "candidate-7",
            TenantId = "tenant-7",
            ReleaseId = "release-9",
            EndpointIdentity = "honua.example/api/v1/studio/ai/chat",
            ActionId = "compose-map",
            RunNonce = "run-nonce-unique",
            RequestedBy = "apikey:api-key:00000000-0000-0000-0000-000000000007"
        },
        System = "system prompt",
        Messages = [new StudioAiMessage { Role = StudioAiRole.User, Content = "request bytes" }]
    };

    private static StudioAiChatRequest WithAcceptedJson(byte[] raw) => new()
    {
        AcceptedRequestJson = raw,
        Certification = Request().Certification,
        System = Request().System,
        Messages = Request().Messages
    };

    private static IReadOnlyList<StudioAiChatEvent> Events() =>
    [
        new() { Type = StudioAiChatEventType.MessageStart, Model = "model-v1" },
        new() { Type = StudioAiChatEventType.TextDelta, Text = "selected response" },
        new() { Type = StudioAiChatEventType.MessageStop, StopReason = StudioAiStopReason.EndTurn }
    ];

}
