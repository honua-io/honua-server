// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.Scene;
using Honua.Protocols.Scene.Models;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Protocols.Scene;

[Protocol(TestProtocols.Scene)]
public sealed class SceneAccessEnvelopeServiceTests
{
    private const string SigningKey = "test-signing-key-please-rotate-aHcUZ4tQwT8a";
    private const string SceneId = "fixture-scene";
    private static readonly string[] ExpectedAllowedMethods = ["GET", "HEAD"];

    private static SceneAccessEnvelopeService CreateService(
        TestTimeProvider? timeProvider = null,
        int? ttlMinutes = null,
        string? signingKey = null)
    {
        var options = Monitor(new SceneAccessSigningOptions
        {
            SigningKey = signingKey ?? SigningKey,
            TokenTtlMinutes = ttlMinutes ?? SceneAccessSigningOptions.DefaultTokenTtlMinutes,
            RefreshAfterFractionOfTtl = SceneAccessSigningOptions.DefaultRefreshAfterFraction
        });
        return new SceneAccessEnvelopeService(options, timeProvider ?? new TestTimeProvider());

    }

    private static StaticOptionsMonitor Monitor(SceneAccessSigningOptions value)
        => new StaticOptionsMonitor(value);

    private sealed class StaticOptionsMonitor(SceneAccessSigningOptions value) : IOptionsMonitor<SceneAccessSigningOptions>
    {
        public SceneAccessSigningOptions CurrentValue => value;
        public SceneAccessSigningOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<SceneAccessSigningOptions, string?> listener) => null;
    }

    [UnitTest]
    public void Issue_ReturnsEnvelopeWithExpectedScopeAndExpiry()
    {
        var time = new TestTimeProvider();
        var service = CreateService(time, ttlMinutes: 30);

        var envelope = service.Issue(SceneId);

        envelope.SceneId.Should().Be(SceneId);
        envelope.Token.Should().NotBeNullOrEmpty();
        envelope.Token.Should().Contain(".", "wire format separates payload and signature with a literal '.'");
        envelope.ExpiresAt.Should().Be(time.GetUtcNow().AddMinutes(30));
        envelope.RefreshAfter.Should().Be(time.GetUtcNow().AddMinutes(15));
        envelope.AllowedMethods.Should().BeEquivalentTo(ExpectedAllowedMethods);
    }

    [UnitTest]
    public void Issue_AssetScopeIncludesBaseUrlPath()
    {
        const string baseUrl = "https://example.test/tenant/";
        var service = CreateService();

        var envelope = service.Issue(SceneId, baseUrl);

        var scope = envelope.AssetScopes.Should().ContainSingle().Which;
        scope.PathPrefix.Should().Be("/tenant/scenes/fixture-scene/");
        new Uri(Honua.Scene.SceneUrls.AbsoluteCopcUrl(baseUrl, SceneId)).AbsolutePath
            .Should().StartWith(scope.PathPrefix);
    }

    [UnitTest]
    public void Issue_TokenStringEncodingIsRedactedInToString()
    {
        var service = CreateService();
        var envelope = service.Issue(SceneId);

        // Confidence guard: the response object must never embed a token in
        // its default string representation, so accidental string interpolation
        // in a log call cannot leak the credential.
        envelope.ToString().Should().NotContain(envelope.Token);
        envelope.ToString().Should().Contain("[redacted]");
    }

    [UnitTest]
    public void Validate_HappyPath_ReturnsAllowed()
    {
        var service = CreateService();
        var envelope = service.Issue(SceneId);

        var result = service.Validate(envelope.Token, SceneId);

        result.Should().Be(EnvelopeValidationResult.Allowed);
    }

    [UnitTest]
    public void Validate_ExpiredToken_ReturnsExpired()
    {
        var time = new TestTimeProvider();
        var service = CreateService(time, ttlMinutes: 5);
        var envelope = service.Issue(SceneId);

        time.Advance(TimeSpan.FromMinutes(6));

        var result = service.Validate(envelope.Token, SceneId);

        result.Should().Be(EnvelopeValidationResult.Expired);
    }

    [UnitTest]
    public void Validate_TamperedSignature_ReturnsTampered()
    {
        var service = CreateService();
        var envelope = service.Issue(SceneId);

        // Flip the last hex digit of the signature.
        var tampered = envelope.Token[..^1] + (envelope.Token[^1] == '0' ? '1' : '0');

        var result = service.Validate(tampered, SceneId);

        result.Should().Be(EnvelopeValidationResult.Tampered);
    }

    [UnitTest]
    public void Validate_TamperedPayload_ReturnsTampered()
    {
        var service = CreateService();
        var envelope = service.Issue(SceneId);

        // Mutate the payload (left of the '.' separator). The HMAC will no
        // longer cover the modified bytes so verification must fail before
        // any field check.
        var dotIndex = envelope.Token.LastIndexOf('.');
        var payload = envelope.Token[..dotIndex];
        var signature = envelope.Token[dotIndex..];
        // Replace one base64url char with a different valid char.
        var first = payload[0];
        var swapped = first == 'A' ? 'B' : 'A';
        var tampered = swapped + payload[1..] + signature;

        var result = service.Validate(tampered, SceneId);

        result.Should().Be(EnvelopeValidationResult.Tampered);
    }

    [UnitTest]
    public void Validate_DifferentSigningKey_ReturnsTampered()
    {
        // Issuer used a different key than the verifier. From the verifier's
        // perspective this is indistinguishable from a forged signature.
        var issuer = CreateService(signingKey: "alternate-signing-key-3xMq9pQ7vY2nE6");
        var verifier = CreateService();

        var envelope = issuer.Issue(SceneId);
        var result = verifier.Validate(envelope.Token, SceneId);

        result.Should().Be(EnvelopeValidationResult.Tampered);
    }

    [UnitTest]
    public void Validate_WrongScene_ReturnsWrongScene()
    {
        var service = CreateService();
        var envelope = service.Issue(SceneId);

        var result = service.Validate(envelope.Token, "different-scene");

        result.Should().Be(EnvelopeValidationResult.WrongScene);
    }

    [UnitTest]
    public void Validate_MissingToken_ReturnsTampered()
    {
        var service = CreateService();

        service.Validate(string.Empty, SceneId)
            .Should().Be(EnvelopeValidationResult.Tampered);
        service.Validate(null!, SceneId)
            .Should().Be(EnvelopeValidationResult.Tampered);
        service.Validate("not-a-valid-token-format", SceneId)
            .Should().Be(EnvelopeValidationResult.Tampered);
    }

    [UnitTest]
    public void Validate_GarbledBase64Url_ReturnsTampered()
    {
        var service = CreateService();

        var result = service.Validate("!!!.deadbeef", SceneId);

        result.Should().Be(EnvelopeValidationResult.Tampered);
    }

    [UnitTest]
    public void Issue_ThrowsWhenSigningKeyMissing()
    {
        var options = Monitor(new SceneAccessSigningOptions
        {
            SigningKey = string.Empty
        });
        var service = new SceneAccessEnvelopeService(options, new TestTimeProvider());
        Action act = () => _ = service.Issue(SceneId);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*SigningKey*");
    }

    [UnitTest]
    public void Issue_ThrowsWhenSigningKeyTooShort()
    {
        var options = Monitor(new SceneAccessSigningOptions
        {
            SigningKey = "short-key"
        });
        var service = new SceneAccessEnvelopeService(options, new TestTimeProvider());
        Action act = () => _ = service.Issue(SceneId);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*32*");
    }

    [UnitTest]
    public void Validate_AccessPolicyChangedAfterIssue_ReturnsTampered()
    {
        var service = CreateService();
        var originalPolicy = new Honua.Core.Features.Security.Domain.AccessPolicy
        {
            AllowAnonymous = false,
            AllowedRoles = ["analyst"]
        };
        var tightenedPolicy = new Honua.Core.Features.Security.Domain.AccessPolicy
        {
            AllowAnonymous = false,
            AllowedRoles = ["admin"]
        };

        var envelope = service.Issue(SceneId, originalPolicy);

        service.Validate(envelope.Token, SceneId, originalPolicy)
            .Should().Be(EnvelopeValidationResult.Allowed);
        service.Validate(envelope.Token, SceneId, tightenedPolicy)
            .Should().Be(EnvelopeValidationResult.Tampered);
    }

    [UnitTest]
    public void Validate_EquivalentPolicyWithReorderedRoles_ReturnsAllowed()
    {
        var service = CreateService();
        var issuedPolicy = new Honua.Core.Features.Security.Domain.AccessPolicy
        {
            AllowedRoles = ["viewer", "analyst"]
        };
        var equivalentPolicy = new Honua.Core.Features.Security.Domain.AccessPolicy
        {
            AllowedRoles = ["analyst", "viewer"]
        };

        var envelope = service.Issue(SceneId, issuedPolicy);

        service.Validate(envelope.Token, SceneId, equivalentPolicy)
            .Should().Be(EnvelopeValidationResult.Allowed);
    }

    [UnitTest]
    public void Validate_MaxTokenTtlMinutes_IsAtMost60()
    {
        SceneAccessSigningOptions.MaxTokenTtlMinutes.Should().BeLessOrEqualTo(60);
    }

    [UnitTest]
    public void Validate_MaxTtlTokenWithinClockSkew_ReturnsAllowed()
    {
        var time = new TestTimeProvider();
        var service = CreateService(time, ttlMinutes: SceneAccessSigningOptions.MaxTokenTtlMinutes);
        var envelope = service.Issue(SceneId);

        time.Advance(TimeSpan.FromSeconds(-30));

        service.Validate(envelope.Token, SceneId)
            .Should().Be(EnvelopeValidationResult.Allowed);
    }

    [UnitTest]
    public void Validate_TokenExceedingMaxTtlPlusSkew_ReturnsExpired()
    {
        var time = new TestTimeProvider();
        var service = CreateService(time, ttlMinutes: SceneAccessSigningOptions.MaxTokenTtlMinutes);
        var envelope = service.Issue(SceneId);

        time.Advance(TimeSpan.FromMinutes(-5));

        service.Validate(envelope.Token, SceneId)
            .Should().Be(EnvelopeValidationResult.Expired);
    }

    [UnitTest]
    public void Validate_LegacyTokenWithoutPolicyFingerprint_ReturnsTampered()
    {
        var time = new TestTimeProvider();
        var service = CreateService(time);
        var expiresAt = time.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds();
        var payloadJson = $$"""{"s":"{{SceneId}}","e":{{expiresAt}}}""";
        var encodedPayload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(payloadJson))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var mac = System.Security.Cryptography.HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(SigningKey),
            System.Text.Encoding.UTF8.GetBytes($"{SceneId}\n{expiresAt}"));
        var legacyToken = $"{encodedPayload}.{Convert.ToHexStringLower(mac)}";

        service.Validate(legacyToken, SceneId)
            .Should().Be(EnvelopeValidationResult.Tampered);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(SceneAccessSigningOptions.MaxTokenTtlMinutes + 1)]
    [Trait("Category", "Unit")]
    public void Issue_ThrowsWhenTokenTtlMinutesOutOfRange(int ttlMinutes)
    {
        // Out-of-range TTL must throw InvalidOperationException so the scene
        // endpoints' catch (InvalidOperationException) blocks can surface a
        // structured 500 + OptionsMisconfigured log. Data-annotation validation
        // would throw OptionsValidationException, which the catch sites do not
        // intercept.
        var options = Monitor(new SceneAccessSigningOptions
        {
            SigningKey = SigningKey,
            TokenTtlMinutes = ttlMinutes
        });
        var service = new SceneAccessEnvelopeService(options, new TestTimeProvider());
        Action act = () => _ = service.Issue(SceneId);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*TokenTtlMinutes*");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(-0.01)]
    [InlineData(1.01)]
    [InlineData(double.NaN)]
    [Trait("Category", "Unit")]
    public void Issue_ThrowsWhenRefreshFractionOutOfRange(double fraction)
    {
        var options = Monitor(new SceneAccessSigningOptions
        {
            SigningKey = SigningKey,
            RefreshAfterFractionOfTtl = fraction
        });
        var service = new SceneAccessEnvelopeService(options, new TestTimeProvider());
        Action act = () => _ = service.Issue(SceneId);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*RefreshAfterFractionOfTtl*");
    }

    [UnitTest]
    public void Validate_SecondarySigningKeyAndKeyId_SupportsZeroDowntimeRollover()
    {
        const string oldKey = "old-signing-key-value-please-keep-safe-1234";
        const string newKey = "new-signing-key-value-please-keep-safe-5678";

        var oldIssuer = new SceneAccessEnvelopeService(
            Monitor(new SceneAccessSigningOptions { SigningKey = oldKey, KeyId = "k1" }),
            new TestTimeProvider());
        var envelope = oldIssuer.Issue(SceneId);

        var rotatedVerifier = new SceneAccessEnvelopeService(
            Monitor(new SceneAccessSigningOptions
            {
                SigningKey = newKey,
                KeyId = "k2",
                SecondarySigningKey = oldKey,
                SecondaryKeyId = "k1",
            }),
            new TestTimeProvider());

        rotatedVerifier.Validate(envelope.Token, SceneId)
            .Should().Be(EnvelopeValidationResult.Allowed);
        rotatedVerifier.Validate(rotatedVerifier.Issue(SceneId).Token, SceneId)
            .Should().Be(EnvelopeValidationResult.Allowed);
    }

    [UnitTest]
    public void Validate_PrincipalFingerprint_RejectsDifferentAuthenticatedUserButAllowsDelegatedTokenOnlyRead()
    {
        var service = CreateService();
        var alice = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim("sub", "alice-123")],
                authenticationType: "Bearer"));
        var bob = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity(
                [new System.Security.Claims.Claim("sub", "bob-456")],
                authenticationType: "Bearer"));
        var anonymous = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity());

        var envelope = service.Issue(new SceneAccessIssueRequest { SceneId = SceneId, Principal = alice });

        service.Validate(new SceneAccessValidationRequest { RawToken = envelope.Token, RequestedSceneId = SceneId, CurrentPrincipal = alice })
            .Should().Be(EnvelopeValidationResult.Allowed);
        service.Validate(new SceneAccessValidationRequest { RawToken = envelope.Token, RequestedSceneId = SceneId, CurrentPrincipal = bob })
            .Should().Be(EnvelopeValidationResult.Tampered);
        service.Validate(new SceneAccessValidationRequest { RawToken = envelope.Token, RequestedSceneId = SceneId, CurrentPrincipal = anonymous })
            .Should().Be(EnvelopeValidationResult.Allowed);
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 5, 3, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
