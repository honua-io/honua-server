// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Infrastructure.Authentication;

internal sealed class LocalRotatingOidcServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly List<RSA> _ownedKeys = [];
    private volatile string _jwksJson;
    private int _jwksRequestCount;

    public LocalRotatingOidcServer()
    {
        var rsa = RSA.Create(2048);
        _ownedKeys.Add(rsa);
        CurrentKey = new RsaSecurityKey(rsa) { KeyId = "key-1" };
        _jwksJson = BuildJwksJson(rsa, "key-1");

        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        BaseUrl = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add($"{BaseUrl}/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public string BaseUrl { get; }

    public bool EndsIssuerWithSlash { get; init; }

    public string Issuer => EndsIssuerWithSlash ? BaseUrl + "/" : BaseUrl;

    public RsaSecurityKey CurrentKey { get; private set; }

    public int JwksRequestCount => Volatile.Read(ref _jwksRequestCount);

    public RsaSecurityKey RotateKey(string newKid)
    {
        var rsa = RSA.Create(2048);
        _ownedKeys.Add(rsa);
        CurrentKey = new RsaSecurityKey(rsa) { KeyId = newKid };
        _jwksJson = BuildJwksJson(rsa, newKid);
        return CurrentKey;
    }

    public void Dispose()
    {
        _listener.Close();
        foreach (var key in _ownedKeys)
        {
            key.Dispose();
        }
    }

    private async Task ServeAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                break;
            }

            await WriteResponseAsync(context).ConfigureAwait(false);
        }
    }

    private async Task WriteResponseAsync(HttpListenerContext context)
    {
        var path = context.Request.Url?.AbsolutePath ?? string.Empty;
        string? body = null;
        if (path.Equals("/.well-known/openid-configuration", StringComparison.OrdinalIgnoreCase))
        {
            body = $$"""
                {"issuer":"{{Issuer}}","jwks_uri":"{{BaseUrl}}/jwks","authorization_endpoint":"{{BaseUrl}}/authorize","token_endpoint":"{{BaseUrl}}/token","response_types_supported":["code"],"subject_types_supported":["public"],"id_token_signing_alg_values_supported":["RS256"]}
                """;
        }
        else if (path.Equals("/jwks", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref _jwksRequestCount);
            body = _jwksJson;
        }

        var bytes = Encoding.UTF8.GetBytes(body ?? string.Empty);
        context.Response.StatusCode = body is null ? 404 : 200;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = bytes.Length;
        try
        {
            await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            context.Response.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
            // Listener closed during test teardown.
        }
    }

    private static string BuildJwksJson(RSA rsa, string kid)
    {
        var p = rsa.ExportParameters(false);
        var n = Base64UrlEncoder.Encode(p.Modulus);
        var e = Base64UrlEncoder.Encode(p.Exponent);
        return $$"""{"keys":[{"kty":"RSA","use":"sig","kid":"{{kid}}","alg":"RS256","n":"{{n}}","e":"{{e}}"}]}""";
    }
}
