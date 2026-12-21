// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace Honua.ControlPlane.Security;

internal sealed class VaultTransitSettings
{
    private VaultTransitSettings() { }

    public required Uri Address { get; init; }
    public required string TransitMount { get; init; }
    public required string RingKey { get; init; }
    public string? ConnectionKey { get; init; }
    public required string AuthMount { get; init; }
    public required string Role { get; init; }
    public required string JwtFile { get; init; }

    public static VaultTransitSettings Read(IConfigurationSection section, ManagedKeyUse use)
    {
        var address = ManagedKeyProviderSettings.Require(section, "VaultAddress");
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/"
            || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            throw new InvalidOperationException("'Operations:SecretChannel:VaultAddress' must be an HTTPS origin.");
        }

        var ring = ReadName(section, "VaultTransitKey");
        var connection = use == ManagedKeyUse.Server ? ReadName(section, "VaultTransitConnectionKey") : null;
        if (connection is not null)
        {
            ManagedKeyProviderSettings.EnsureDistinct(ring, connection);
        }
        return new VaultTransitSettings
        {
            Address = uri,
            TransitMount = ReadName(section, "VaultTransitMount", "transit"),
            RingKey = ring,
            ConnectionKey = connection,
            AuthMount = ReadName(section, "VaultAuthMount", "jwt"),
            Role = ManagedKeyProviderSettings.Require(section, "VaultRole"),
            JwtFile = ManagedKeyProviderSettings.Require(section, "VaultJwtFile")
        };
    }

    private static string ReadName(IConfigurationSection section, string setting, string? fallback = null)
    {
        var value = fallback is not null && section[setting] is null
            ? fallback
            : ManagedKeyProviderSettings.Require(section, setting);
        return ManagedKeyProviderSettings.IsName(value)
            ? value
            : throw new InvalidOperationException($"'Operations:SecretChannel:{setting}' must be a Vault path segment.");
    }
}

internal sealed class VaultTransitWrappingKey(
    VaultTransitSettings settings,
    string keyName,
    HttpMessageHandler? handler = null) : IManagedWrappingKey, IDisposable
{
    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        BaseAddress = settings.Address,
        MaxResponseContentBufferSize = 64 * 1024,
        Timeout = TimeSpan.FromSeconds(10)
    };
    private readonly SemaphoreSlim _loginLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _renewAfter;

    public async Task<byte[]> WrapAsync(byte[] plaintext, ManagedKeyContext context, CancellationToken cancellationToken)
        => Encoding.UTF8.GetBytes(await TransitAsync(
            new TransitRequest("encrypt", "plaintext", Convert.ToBase64String(plaintext)), context, cancellationToken)
            .ConfigureAwait(false));

    public async Task<byte[]> UnwrapAsync(byte[] ciphertext, ManagedKeyContext context, CancellationToken cancellationToken)
        => Convert.FromBase64String(await TransitAsync(
            new TransitRequest("decrypt", "ciphertext", Encoding.UTF8.GetString(ciphertext)), context, cancellationToken)
            .ConfigureAwait(false));

    private async Task<string> TransitAsync(
        TransitRequest transit, ManagedKeyContext context, CancellationToken cancellationToken)
    {
        var request = new VaultRequest($"v1/{settings.TransitMount}/{transit.Operation}/{keyName}",
            (transit.InputName, transit.Input),
            ("associated_data", Convert.ToBase64String(context.GetAssociatedData())));
        var output = transit.Operation == "encrypt" ? "ciphertext" : "plaintext";
        try
        {
            var token = await GetTokenAsync(rejectedToken: null, cancellationToken).ConfigureAwait(false);
            using var initial = await PostAsync(request, token, cancellationToken).ConfigureAwait(false);
            if (initial.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                token = await GetTokenAsync(token, cancellationToken).ConfigureAwait(false);
                using var retry = await PostAsync(request, token, cancellationToken).ConfigureAwait(false);
                return await ReadTransitResponseAsync(retry, output, cancellationToken).ConfigureAwait(false);
            }

            return await ReadTransitResponseAsync(initial, output, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or KeyNotFoundException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new CryptographicException("Vault Transit could not use the configured workload identity and wrapping key.");
        }
    }

    private async Task<string> GetTokenAsync(string? rejectedToken, CancellationToken cancellationToken)
    {
        await _loginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_token is { } token && DateTimeOffset.UtcNow < _renewAfter
                && !string.Equals(token, rejectedToken, StringComparison.Ordinal))
            {
                return token;
            }

            var jwt = (await File.ReadAllTextAsync(settings.JwtFile, cancellationToken).ConfigureAwait(false)).Trim();
            if (jwt.Length == 0)
            {
                throw new CryptographicException("Vault workload identity is unavailable.");
            }

            var login = new VaultRequest($"v1/auth/{settings.AuthMount}/login", ("jwt", jwt), ("role", settings.Role));
            using var response = await PostAsync(login, token: null, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var body = await ParseAsync(response, cancellationToken).ConfigureAwait(false);
            var auth = body.RootElement.GetProperty("auth");
            var leaseSeconds = auth.GetProperty("lease_duration").GetInt32();
            _token = RequireString(auth, "client_token");
            _renewAfter = DateTimeOffset.UtcNow.AddSeconds(leaseSeconds > 30 ? leaseSeconds - 30 : 0);
            return _token;
        }
        finally
        {
            _loginLock.Release();
        }
    }

    private async Task<HttpResponseMessage> PostAsync(VaultRequest form, string? token, CancellationToken cancellationToken)
    {
        var payload = new ArrayBufferWriter<byte>();
        try
        {
            using (var writer = new Utf8JsonWriter(payload))
            {
                writer.WriteStartObject();
                writer.WriteString(form.First.Name, form.First.Value);
                writer.WriteString(form.Second.Name, form.Second.Value);
                writer.WriteEndObject();
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, form.Path);
            request.Content = new ReadOnlyMemoryContent(payload.WrittenMemory);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            if (token is not null)
            {
                request.Headers.Add("X-Vault-Token", token);
            }

            return await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            payload.Clear();
        }
    }

    private static async Task<string> ReadTransitResponseAsync(HttpResponseMessage response, string output, CancellationToken cancellationToken)
    {
        response.EnsureSuccessStatusCode();
        using var body = await ParseAsync(response, cancellationToken).ConfigureAwait(false);
        return RequireString(body.RootElement.GetProperty("data"), output);
    }

    private static async Task<JsonDocument> ParseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string RequireString(JsonElement element, string name)
        => element.GetProperty(name).GetString() is { Length: > 0 } value
            ? value
            : throw new CryptographicException("Vault returned an incomplete response.");

    private readonly record struct TransitRequest(string Operation, string InputName, string Input);

    private readonly record struct VaultRequest(string Path, (string Name, string Value) First,
        (string Name, string Value) Second);

    public void Dispose()
    {
        _http.Dispose();
        _loginLock.Dispose();
    }
}
