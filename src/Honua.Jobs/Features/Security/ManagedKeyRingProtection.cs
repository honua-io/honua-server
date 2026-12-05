// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.ControlPlane.Security;

internal sealed class ManagedKeyRingProtection(IManagedWrappingKey wrappingKey) : IDisposable, IXmlEncryptor
{
    internal const string Purpose = "Honua.Server.DataProtectionKeyRing.v1";
    internal const string ApplicationName = "Honua.Server";
    private static readonly XName _ciphertextName = XName.Get("ciphertext", "urn:honua:dataprotection:managed:v1");
    private static readonly XName _encryptedSecretName = XName.Get("encryptedSecret", "http://schemas.asp.net/2015/03/dataProtection");
    private readonly ManagedKeyEnvelope _envelope = new(wrappingKey);

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(ManagedKeyRingDecryptor))]
    public static void Register(IServiceCollection services, Func<IServiceProvider, IManagedWrappingKey> createKey)
    {
        services.AddDataProtection().SetApplicationName(ApplicationName);
        services.AddSingleton(sp => new ManagedKeyRingProtection(createKey(sp)));
        services.AddOptions<KeyManagementOptions>().Configure<ManagedKeyRingProtection>(
            static (options, protection) => options.XmlEncryptor = protection);
    }

    public static void RegisterPostgresRepository(IServiceCollection services)
    {
        services.AddSingleton(static sp => new PostgresDataProtectionKeyRepository(
            sp.GetRequiredService<NpgsqlDataSource>(), sp.GetRequiredService<JobStoreDatabase>()));
        services.AddOptions<KeyManagementOptions>().Configure<PostgresDataProtectionKeyRepository>(
            static (options, repository) => options.XmlRepository = repository);
    }

    public Task VerifyKeyAsync(CancellationToken cancellationToken)
        => _envelope.VerifyAsync(Purpose, connectionId: null, cancellationToken);

    public static async Task ValidateAsync(
        IReadOnlyCollection<XElement> elements, ManagedKeyRingProtection protection, CancellationToken cancellationToken = default)
    {
        DataProtectionKeyElementProtection.EnsureAllProtected(elements);
        var decryptorType = typeof(ManagedKeyRingDecryptor);
        var expectedDecryptor = decryptorType.FullName + ", " + decryptorType.Assembly.GetName().Name;
        foreach (var key in elements.Where(static row => row.Name == "key"))
        {
            var secrets = key.Element("descriptor")!.Descendants(_encryptedSecretName).ToArray();
            if (secrets.Length != 1 ||
                (string?)secrets[0].Attribute("decryptorType") is not { } serializedType ||
                !(serializedType.Equals(expectedDecryptor, StringComparison.Ordinal) ||
                  serializedType.StartsWith(expectedDecryptor + ",", StringComparison.Ordinal)) ||
                secrets[0].Elements().SingleOrDefault() is not { } body)
            {
                throw new CryptographicException("The PostgreSQL key ring contains an unsupported key record.");
            }

            await protection.DecryptAsync(body, cancellationToken).ConfigureAwait(false);
        }
    }

    // ASP.NET Core key manager exposes synchronous interfaces for protecting persisted keys.
    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
        => new(EncryptAsync(plaintextElement).GetAwaiter().GetResult(), typeof(ManagedKeyRingDecryptor));

    private async Task<XElement> EncryptAsync(XElement plaintext)
    {
        var bytes = Encoding.UTF8.GetBytes(plaintext.ToString(SaveOptions.DisableFormatting));
        try
        {
            return new XElement(_ciphertextName, Convert.ToBase64String(
                await _envelope.EncryptAsync(bytes, Purpose).ConfigureAwait(false)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public async Task<XElement> DecryptAsync(XElement ciphertext, CancellationToken cancellationToken = default)
    {
        if (ciphertext.Name != _ciphertextName || ciphertext.HasElements)
        {
            throw new CryptographicException("The PostgreSQL key ring contains an unsupported key envelope.");
        }

        var plaintext = await _envelope.DecryptAsync(Convert.FromBase64String(ciphertext.Value), Purpose,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        try
        {
            using var stream = new MemoryStream(plaintext, writable: false);
            return XElement.Load(stream);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public void Dispose() => (wrappingKey as IDisposable)?.Dispose();
}

/// <summary>Unwraps managed PostgreSQL Data Protection key entries.</summary>
public sealed class ManagedKeyRingDecryptor(IServiceProvider services) : IXmlDecryptor
{
    /// <inheritdoc />
    public XElement Decrypt(XElement encryptedElement)
        => services.GetRequiredService<ManagedKeyRingProtection>().DecryptAsync(encryptedElement).GetAwaiter().GetResult();
}
