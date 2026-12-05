// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.Internal;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.OperationSecretKeyRingProtectionTests;

public sealed class OperationSecretKeyRingProtectionTests
{
    [UnitTest]
    public void Resolve_WithoutCertificatePath_FailsClosed()
    {
        var configuration = new ConfigurationBuilder().Build();

        var action = () => OperationSecretKeyRingProtection.Resolve(configuration);

        action.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{OperationSecretKeyRingProtection.CertificatePathKey}*required*");
    }

    [UnitTest]
    public void Resolve_WithoutCertificatePath_NamesTheDatabaseAsTheReason()
    {
        var configuration = new ConfigurationBuilder().Build();

        var action = () => OperationSecretKeyRingProtection.Resolve(configuration);

        action.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("ConnectionStrings:DefaultConnection")
            .And.Contain(OperationSecretKeyRingProtection.CertificateMaterialKey)
            .And.NotContain("Redis");
    }

    [UnitTest]
    public void Resolve_WithMissingCertificatePath_FailsClosed()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [OperationSecretKeyRingProtection.CertificatePathKey] = "/missing/operation-secrets.pfx",
            })
            .Build();

        var action = () => OperationSecretKeyRingProtection.Resolve(configuration);

        action.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{OperationSecretKeyRingProtection.CertificatePathKey}*no certificate exists*");
    }

    [UnitTest]
    public void UsesDurableKeyRing_TestNeverAndProductionWheneverADatabaseIsShared()
    {
        UsesDurableKeyRing(isDevelopment: false, isTest: true, protectorConfigured: true).Should().BeFalse();
        UsesDurableKeyRing(isDevelopment: false, isTest: false, protectorConfigured: false).Should().BeTrue();
        OperationSecretKeyRingProtection.UsesDurableKeyRing(new KeyRingHost(
            IsDevelopment: false, IsTest: false, KeyRingIsShared: false, ProtectorConfigured: true)).Should().BeFalse();
    }

    [UnitTest]
    public void UsesDurableKeyRing_DevelopmentKeepsAProtectedRingInTheDatabase()
    {
        UsesDurableKeyRing(isDevelopment: true, isTest: false, protectorConfigured: true).Should().BeTrue(
            "a restarted Development container must still read settings protected before the restart");
        UsesDurableKeyRing(isDevelopment: true, isTest: false, protectorConfigured: false).Should().BeFalse(
            "a ring stored beside its ciphertext needs a certificate or secret to protect it");
    }

    [UnitTest]
    public void HasConfiguredProtector_AcceptsASecretOrEitherCertificateSetting()
    {
        foreach (var key in new[]
                 {
                     OperationSecretKeyRingProtection.SecretKey,
                     OperationSecretKeyRingProtection.CertificatePathKey,
                     OperationSecretKeyRingProtection.CertificateMaterialKey,
                 })
        {
            OperationSecretKeyRingProtection.HasConfiguredProtector(Configuration(key, "configured")).Should().BeTrue(key);
        }

        OperationSecretKeyRingProtection.HasConfiguredProtector(Configuration(OperationSecretKeyRingProtection.SecretKey, " "))
            .Should().BeFalse();
    }

    private static bool UsesDurableKeyRing(bool isDevelopment, bool isTest, bool protectorConfigured)
        => OperationSecretKeyRingProtection.UsesDurableKeyRing(new KeyRingHost(
            isDevelopment, isTest, KeyRingIsShared: true, protectorConfigured));

    private static IConfiguration Configuration(string key, string value)
        => new ConfigurationBuilder().AddInMemoryCollection([new(key, value)]).Build();

    // The published image is uid 1001. A root-owned 0640 file is readable when its
    // group is 1001, and a root:root 0640 file is not. Other-read is not required.
    [UnitTest]
    public void MountAccess_AcceptsRootOwnedMode0640ForThePublishedContainerGroup()
    {
        const UnixFileMode mode = OperationSecretKeyRingProtection.RootOwnedGroupReadMode;
        const uint root = 0;

        OperationSecretKeyRingProtection.IsRootOwnedMode0640(
                root,
                OperationSecretKeyRingProtection.PublishedContainerGroupId,
                mode,
                OperationSecretKeyRingProtection.PublishedContainerGroupId)
            .Should().BeTrue();
        OperationSecretKeyRingProtection.IsReadable(
                root,
                OperationSecretKeyRingProtection.PublishedContainerGroupId,
                mode,
                OperationSecretKeyRingProtection.PublishedContainerUserId,
                OperationSecretKeyRingProtection.PublishedContainerGroupId)
            .Should().BeTrue();

        OperationSecretKeyRingProtection.IsRootOwnedMode0640(
                root,
                group: root,
                mode,
                OperationSecretKeyRingProtection.PublishedContainerGroupId)
            .Should().BeFalse();
        OperationSecretKeyRingProtection.IsReadable(
                root,
                group: root,
                mode,
                OperationSecretKeyRingProtection.PublishedContainerUserId,
                OperationSecretKeyRingProtection.PublishedContainerGroupId)
            .Should().BeFalse();

        var worldReadable = mode | UnixFileMode.OtherRead;
        OperationSecretKeyRingProtection.IsRootOwnedMode0640(
                root,
                OperationSecretKeyRingProtection.PublishedContainerGroupId,
                worldReadable,
                OperationSecretKeyRingProtection.PublishedContainerGroupId)
            .Should().BeFalse();
        OperationSecretKeyRingProtection.IsReadable(
                root,
                group: root,
                worldReadable,
                OperationSecretKeyRingProtection.PublishedContainerUserId,
                OperationSecretKeyRingProtection.PublishedContainerGroupId)
            .Should().BeTrue();
    }

    [UnitTest]
    public void Resolve_WithMode0640_LoadsThePasswordProtectedPkcs12WithoutOtherRead()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Join(Path.GetTempPath(), $"honua-operation-secrets-{Guid.NewGuid():N}.pfx");
        const string password = "test-password";
        try
        {
            using var source = CreateCertificate();
            File.WriteAllBytes(path, source.Export(X509ContentType.Pkcs12, password));
            File.SetUnixFileMode(path, OperationSecretKeyRingProtection.RootOwnedGroupReadMode);
            File.GetUnixFileMode(path).Should().Be(OperationSecretKeyRingProtection.RootOwnedGroupReadMode);
            (File.GetUnixFileMode(path) & UnixFileMode.OtherRead).Should().Be(UnixFileMode.None);

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [OperationSecretKeyRingProtection.CertificatePathKey] = path,
                    [OperationSecretKeyRingProtection.CertificatePasswordKey] = password,
                })
                .Build();

            using var resolved = OperationSecretKeyRingProtection.Resolve(configuration);
            resolved.HasPrivateKey.Should().BeTrue();
        }
        finally
        {
            if (File.Exists(path))
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.Delete(path);
            }
        }
    }

    [UnitTest]
    public void Resolve_WhenMountIsNotReadable_NamesRootOwned0640AndDoesNotAskForOtherRead()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Join(Path.GetTempPath(), $"honua-operation-secrets-{Guid.NewGuid():N}.pfx");
        const string password = "do-not-echo-this-password";
        try
        {
            using var source = CreateCertificate();
            File.WriteAllBytes(path, source.Export(X509ContentType.Pkcs12, password));
            File.SetUnixFileMode(path, UnixFileMode.None);

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [OperationSecretKeyRingProtection.CertificatePathKey] = path,
                    [OperationSecretKeyRingProtection.CertificatePasswordKey] = password,
                })
                .Build();

            var action = () => OperationSecretKeyRingProtection.Resolve(configuration);

            action.Should().Throw<InvalidOperationException>()
                .WithMessage(
                    $"*0640*uid {OperationSecretKeyRingProtection.PublishedContainerUserId}, gid {OperationSecretKeyRingProtection.PublishedContainerGroupId}*")
                .Where(exception =>
                    exception.Message.Contains("Other-read is not required", StringComparison.Ordinal) &&
                    !exception.Message.Contains("a+r", StringComparison.Ordinal) &&
                    !exception.Message.Contains(password, StringComparison.Ordinal));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                File.Delete(path);
            }
        }
    }

    [UnitTest]
    public void Resolve_WithMalformedPkcs12_RefusesWithoutTheFileBytesOrPassword()
    {
        var path = Path.Join(Path.GetTempPath(), $"honua-operation-secrets-{Guid.NewGuid():N}.pfx");
        var bytes = new byte[] { 1, 2, 3, 4, 5, 9, 9 };
        const string password = "do-not-echo-this-password";
        try
        {
            File.WriteAllBytes(path, bytes);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [OperationSecretKeyRingProtection.CertificatePathKey] = path,
                    [OperationSecretKeyRingProtection.CertificatePasswordKey] = password,
                })
                .Build();

            var action = () => OperationSecretKeyRingProtection.Resolve(configuration);

            action.Should().Throw<InvalidOperationException>()
                .WithMessage("*PKCS#12*")
                .Where(exception =>
                    exception.InnerException == null &&
                    !exception.Message.Contains(password, StringComparison.Ordinal) &&
                    !exception.Message.Contains(Convert.ToHexString(bytes), StringComparison.Ordinal) &&
                    !exception.Message.Contains(Convert.ToBase64String(bytes), StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [UnitTest]
    public void Resolve_WithWrongPkcs12Password_RefusesWithoutThePassword()
    {
        var path = Path.Join(Path.GetTempPath(), $"honua-operation-secrets-{Guid.NewGuid():N}.pfx");
        const string password = "do-not-echo-this-password";
        const string wrongPassword = "still-do-not-echo";
        try
        {
            using var source = CreateCertificate();
            File.WriteAllBytes(path, source.Export(X509ContentType.Pkcs12, password));
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [OperationSecretKeyRingProtection.CertificatePathKey] = path,
                    [OperationSecretKeyRingProtection.CertificatePasswordKey] = wrongPassword,
                })
                .Build();

            var action = () => OperationSecretKeyRingProtection.Resolve(configuration);

            action.Should().Throw<InvalidOperationException>()
                .WithMessage("*PKCS#12*")
                .Where(exception =>
                    exception.InnerException == null &&
                    !exception.Message.Contains(password, StringComparison.Ordinal) &&
                    !exception.Message.Contains(wrongPassword, StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [UnitTest]
    public void Resolve_WithPkcs12Certificate_ReturnsPrivateKeyCertificate()
    {
        var path = Path.Join(Path.GetTempPath(), $"honua-operation-secrets-{Guid.NewGuid():N}.pfx");
        const string password = "test-password";
        try
        {
            using var source = CreateCertificate();
            File.WriteAllBytes(path, source.Export(X509ContentType.Pkcs12, password));
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [OperationSecretKeyRingProtection.CertificatePathKey] = path,
                    [OperationSecretKeyRingProtection.CertificatePasswordKey] = password,
                })
                .Build();

            using var resolved = OperationSecretKeyRingProtection.Resolve(configuration);

            resolved.HasPrivateKey.Should().BeTrue();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [UnitTest]
    public void WritePkcs12Material_FromJsonBundle_ResolvesWithEmbeddedPassword()
    {
        using var source = CreateCertificate();
        const string password = "bundle-password";
        var bundle = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["pkcs12"] = Convert.ToBase64String(source.Export(X509ContentType.Pkcs12, password)),
            ["password"] = password,
        });

        var written = OperationSecretKeyRingProtection.WritePkcs12Material(bundle);
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [OperationSecretKeyRingProtection.CertificatePathKey] = written.Path,
                    [OperationSecretKeyRingProtection.CertificatePasswordKey] = written.Password,
                })
                .Build();

            using var resolved = OperationSecretKeyRingProtection.Resolve(configuration);
            resolved.HasPrivateKey.Should().BeTrue();
        }
        finally
        {
            File.Delete(written.Path);
        }
    }

    [UnitTest]
    public async Task EnsureKeyRingCertificateMaterializedAsync_LoadsInMemoryWithoutCreatingTempPfxFile()
    {
        using var source = CreateCertificate();
        const string password = "memory-bundle-password";
        var bundle = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["pkcs12"] = Convert.ToBase64String(source.Export(X509ContentType.Pkcs12, password)),
            ["password"] = password,
        });

        using var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [OperationSecretKeyRingProtection.CertificateMaterialKey] = bundle,
        });

        await Honua.Server.Startup.StartupConfigurationHelpers.EnsureKeyRingCertificateMaterializedAsync(configuration);

        configuration[OperationSecretKeyRingProtection.CertificatePathKey].Should().BeNullOrEmpty();
        using var protectorCertificate = OperationSecretKeyRingProtection.ResolveProtector(configuration).Certificate;
        protectorCertificate.Should().NotBeNull();
        protectorCertificate!.HasPrivateKey.Should().BeTrue();
    }

    [UnitTest]
    public void WritePkcs12Material_WithGarbage_DoesNotEchoTheMaterial()
    {
        const string material = "not-a-certificate";

        var action = () => OperationSecretKeyRingProtection.WritePkcs12Material(material);

        action.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{OperationSecretKeyRingProtection.CertificateMaterialKey}*")
            .Where(exception => !exception.Message.Contains(material, StringComparison.Ordinal));
    }

    [UnitTest]
    public void IsProtectedElement_RequiresEncryptedSecretDescriptor()
    {
        var protectedKey = new XElement(
            "key",
            new XElement("descriptor", new XElement("encryptedSecret")));
        var legacyKey = new XElement(
            "key",
            new XElement("descriptor", new XElement("descriptor")));

        DataProtectionKeyElementProtection.IsProtected(protectedKey).Should().BeTrue();
        DataProtectionKeyElementProtection.IsProtected(legacyKey).Should().BeFalse();
    }

    [UnitTest]
    public void IsProtectedElement_WithPlaintextDescriptorAndUnrelatedEncryptedSecret_ReturnsFalse()
    {
        var key = new XElement(
            "key",
            new XElement(
                "descriptor",
                new XElement(
                    "descriptor",
                    new XElement("masterKey", new XElement("value", "plaintext")))),
            new XElement("encryptedSecret"));

        DataProtectionKeyElementProtection.IsProtected(key).Should().BeFalse();
    }

    [UnitTest]
    public void IsProtectedElement_WithNamespacedEncryptionMarker_ReturnsFalse()
    {
        XNamespace unrelatedNamespace = "urn:example:unrelated";
        var key = new XElement(
            "key",
            new XElement("descriptor", new XElement(unrelatedNamespace + "encryptedSecret")));

        DataProtectionKeyElementProtection.IsProtected(key).Should().BeFalse();
    }

    // XmlKeyManager.EncryptIfNecessary always wraps the encryptor output as
    // {http://schemas.asp.net/2015/03/dataProtection}encryptedSecret, nested in the
    // single descriptor child it later decrypts. An unqualified name comparison
    // rejects that element and aborts the next startup.
    [UnitTest]
    public void IsProtectedElement_WithDataProtectionEncryptedSecret_ReturnsTrue()
    {
        XNamespace dataProtection = "http://schemas.asp.net/2015/03/dataProtection";
        XNamespace cipher = "urn:honua:dataprotection:rsa-aes-gcm:v1";
        var key = new XElement(
            "key",
            new XAttribute("id", "11111111-1111-1111-1111-111111111111"),
            new XElement(
                "descriptor",
                new XElement(
                    "descriptor",
                    new XElement("encryption", new XAttribute("algorithm", "AES_256_CBC")),
                    new XElement("validation", new XAttribute("algorithm", "HMACSHA256")),
                    new XElement(
                        dataProtection + "encryptedSecret",
                        new XAttribute("decryptorType", "Honua.Server.Features.Operations.RsaAesGcmKeyRingDecryptor"),
                        new XElement(cipher + "key")))));

        DataProtectionKeyElementProtection.IsProtected(key).Should().BeTrue();
    }

    [UnitTest]
    public void IsProtectedElement_WithRevocationMetadata_ReturnsTrue()
    {
        var revocation = new XElement(
            "revocation",
            new XElement("revocationDate", "2026-10-06T00:00:00Z"));

        DataProtectionKeyElementProtection.IsProtected(revocation).Should().BeTrue();
    }

    // A private key on disk gets a unique name and 0600 at creation time, not a fixed
    // /tmp path tightened after the bytes land - otherwise a shared host leaves a
    // readable window, a symlink can be pre-created, and two processes clobber
    // each other's certificate.
    [UnitTest]
    public void WritePkcs12Material_CreatesAPrivateUniqueFile()
    {
        using var source = CreateCertificate();
        var material = Convert.ToBase64String(source.Export(X509ContentType.Pkcs12));

        var first = OperationSecretKeyRingProtection.WritePkcs12Material(material);
        var second = OperationSecretKeyRingProtection.WritePkcs12Material(material);
        try
        {
            second.Path.Should().NotBe(first.Path, "two processes must not share one keyring path");
            File.Exists(first.Path).Should().BeTrue();
            File.Exists(second.Path).Should().BeTrue();

            if (!OperatingSystem.IsWindows())
            {
                File.GetUnixFileMode(first.Path).Should()
                    .Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally
        {
            File.Delete(first.Path);
            File.Delete(second.Path);
        }
    }

    [UnitTest]
    public void AotKeyRing_RoundTripsAcrossProvidersThatShareTheCertificate()
    {
        using var certificate = CreateCertificate();
        var repository = new MemoryKeyRepository();
        var first = Protect(repository, certificate, "approved-secret");
        var second = Unprotect(repository, certificate, first);

        second.Should().Be("approved-secret");
        repository.Elements.Should().ContainSingle();
        var stored = repository.Elements[0];
        DataProtectionKeyElementProtection.IsProtected(stored).Should().BeTrue();
        XNamespace dataProtection = "http://schemas.asp.net/2015/03/dataProtection";
        stored.Descendants(dataProtection + "encryptedSecret").Should().ContainSingle();
        stored.Descendants("encryptedSecret").Should().BeEmpty();
    }

    // DataProtection re-creates the decryptor from the type name it wrote into the key XML,
    // through the DI-aware IActivator (SimpleActivator: .ctor(IServiceProvider), then .ctor()).
    // This is the exact path that threw MissingMethodException on the Native AOT Lambda
    // (honua-release run 38038435904, image nightly-lambda-aot-798d517-amd64).
    [UnitTest]
    public void AotKeyRing_DecryptorTypeNameWrittenToTheRing_ActivatesThroughDataProtection()
    {
        using var certificate = CreateCertificate();
        var repository = new MemoryKeyRepository();
        _ = Protect(repository, certificate, "approved-secret");
        XNamespace dataProtection = "http://schemas.asp.net/2015/03/dataProtection";
        var encryptedSecret = repository.Elements.Should().ContainSingle().Subject
            .Descendants(dataProtection + "encryptedSecret").Should().ContainSingle().Subject;
        var decryptorTypeName = encryptedSecret.Attribute("decryptorType")!.Value;

        using var provider = BuildProvider(new MemoryKeyRepository(), certificate);
        var activator = provider.GetRequiredService<IActivator>();
        var decryptor = (IXmlDecryptor)activator.CreateInstance(typeof(IXmlDecryptor), decryptorTypeName);

        decryptorTypeName.Should().Be(typeof(RsaAesGcmKeyRingDecryptor).AssemblyQualifiedName);
        decryptor.Should().BeOfType<RsaAesGcmKeyRingDecryptor>();
        decryptor.Decrypt(encryptedSecret.Elements().Single()).Name.LocalName.Should().Be("masterKey");
    }

    // A JIT host can always reflect the decryptor constructor, so the activation test above
    // cannot fail there. Native AOT only keeps the constructor metadata because the
    // production registration roots it; this pins that root to the constructor
    // SimpleActivator actually looks up.
    [UnitTest]
    public void AotKeyRing_ProductionRegistration_RootsTheConstructorDataProtectionActivates()
    {
        var registration = typeof(RsaAesGcmKeyRingProtection).GetMethod(
            nameof(RsaAesGcmKeyRingProtection.ProtectKeysWithRsaAesGcm),
            BindingFlags.Public | BindingFlags.Static)!;

        var roots = registration.GetCustomAttributes<DynamicDependencyAttribute>()
            .Where(root => root.Type == typeof(RsaAesGcmKeyRingDecryptor))
            .ToArray();

        roots.Should().ContainSingle();
        roots[0].MemberTypes.Should().HaveFlag(DynamicallyAccessedMemberTypes.PublicConstructors);
        typeof(RsaAesGcmKeyRingDecryptor).GetConstructor([typeof(IServiceProvider)])
            .Should().NotBeNull("SimpleActivator resolves .ctor(IServiceProvider) by reflection");
    }

    // Before both runtimes shared one format, JIT nodes wrote certificate EncryptedXml keys and
    // native AOT nodes could not read them, so a JIT-to-AOT upgrade or a rollback lost every
    // protected row. The production registration must still read a ring the JIT path wrote.
    [UnitTest]
    public void KeyRing_WrittenByTheLegacyJitCertificateProtector_StaysReadable()
    {
        using var certificate = CreateCertificate();
        var repository = new MemoryKeyRepository();
        string legacyPayload;
        using (var legacy = BuildLegacyJitProvider(repository, certificate))
        {
            legacyPayload = legacy.GetDataProtector("Honua.Server.Operations").Protect("legacy-secret");
        }

        DecryptorTypes(repository).Should().ContainSingle()
            .Which.Should().StartWith("Microsoft.AspNetCore.DataProtection.XmlEncryption.EncryptedXmlDecryptor");

        Unprotect(repository, certificate, legacyPayload).Should().Be("legacy-secret");
    }

    [UnitTest]
    public void KeyRing_WithLegacyAndCurrentKeys_UnprotectsPayloadsFromBoth()
    {
        using var certificate = CreateCertificate();
        var repository = new MemoryKeyRepository();
        string legacyPayload;
        using (var legacy = BuildLegacyJitProvider(repository, certificate))
        {
            legacyPayload = legacy.GetDataProtector("Honua.Server.Operations").Protect("legacy-secret");
        }

        string currentPayload;
        using (var current = BuildProvider(repository, certificate))
        {
            // A key activated after the legacy one becomes the default, as at the next rotation.
            var keyManager = current.GetRequiredService<Microsoft.AspNetCore.DataProtection.KeyManagement.IKeyManager>();
            keyManager.CreateNewKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(90));
            currentPayload = current.GetDataProtector("Honua.Server.Operations").Protect("current-secret");
        }

        DecryptorTypes(repository).Should().HaveCount(2)
            .And.Contain(typeof(RsaAesGcmKeyRingDecryptor).AssemblyQualifiedName);
        using var reader = BuildProvider(repository, certificate);
        var protector = reader.GetDataProtector("Honua.Server.Operations");
        protector.Unprotect(legacyPayload).Should().Be("legacy-secret");
        protector.Unprotect(currentPayload).Should().Be("current-secret");
    }

    [UnitTest]
    public void KeyRing_ProductionRegistration_WritesOnlyTheSharedFormat()
    {
        using var certificate = CreateCertificate();
        var repository = new MemoryKeyRepository();
        _ = Protect(repository, certificate, "approved-secret");

        DecryptorTypes(repository).Should().ContainSingle()
            .Which.Should().Be(typeof(RsaAesGcmKeyRingDecryptor).AssemblyQualifiedName);
    }

    private static string[] DecryptorTypes(MemoryKeyRepository repository)
    {
        XNamespace dataProtection = "http://schemas.asp.net/2015/03/dataProtection";
        return repository.Elements
            .SelectMany(element => element.Descendants(dataProtection + "encryptedSecret"))
            .Select(secret => secret.Attribute("decryptorType")!.Value)
            .ToArray();
    }

    private static ServiceProvider BuildLegacyJitProvider(MemoryKeyRepository repository, X509Certificate2 certificate)
    {
        var services = new ServiceCollection();
        services.AddDataProtection()
            .SetApplicationName("Honua.Server")
            .AddKeyManagementOptions(options => options.XmlRepository = repository)
            .ProtectKeysWithCertificate(certificate);
        return services.BuildServiceProvider();
    }

    private static string Protect(MemoryKeyRepository repository, X509Certificate2 certificate, string value)
    {
        using var provider = BuildProvider(repository, certificate);
        return provider.GetDataProtector("Honua.Server.Operations").Protect(value);
    }

    private static string Unprotect(MemoryKeyRepository repository, X509Certificate2 certificate, string value)
    {
        using var provider = BuildProvider(repository, certificate);
        return provider.GetDataProtector("Honua.Server.Operations").Unprotect(value);
    }

    private static ServiceProvider BuildProvider(MemoryKeyRepository repository, X509Certificate2 certificate)
    {
        var services = new ServiceCollection();
        services.AddDataProtection()
            .SetApplicationName("Honua.Server")
            .AddKeyManagementOptions(options => options.XmlRepository = repository)
            .ProtectKeysWithRsaAesGcm(certificate);
        return services.BuildServiceProvider();
    }

    private sealed class MemoryKeyRepository : IXmlRepository
    {
        public List<XElement> Elements { get; } = new();

        public IReadOnlyCollection<XElement> GetAllElements()
            => Elements.Select(element => new XElement(element)).ToArray();

        public void StoreElement(XElement element, string friendlyName)
            => Elements.Add(new XElement(element));
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Honua operation secret test",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddMinutes(10));
    }
}

[CollectionDefinition("OperationSecretTemporaryDirectory", DisableParallelization = true)]
public sealed class OperationSecretTemporaryDirectoryTestGroup;

[Collection("OperationSecretTemporaryDirectory")]
public sealed class OperationSecretTemporaryDirectoryTests
{
    [UnitTest]
    public void WritePkcs12Material_WithMissingTemporaryRoot_CreatesRootAndCertificate()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var original = Environment.GetEnvironmentVariable("TMPDIR");
        var root = Path.Join(Path.GetTempPath(), $"honua-keyring-test-{Guid.NewGuid():N}", "honua");
        try
        {
            Environment.SetEnvironmentVariable("TMPDIR", root);
            var written = OperationSecretKeyRingProtection.WritePkcs12Material(Convert.ToBase64String([1, 2, 3]));

            Path.GetDirectoryName(written.Path).Should().Be(root);
            File.ReadAllBytes(written.Path).Should().Equal(1, 2, 3);
            File.GetUnixFileMode(written.Path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", original);
            var parent = Path.GetDirectoryName(root)!;
            if (Directory.Exists(parent))
            {
                Directory.Delete(parent, recursive: true);
            }
        }
    }
}
