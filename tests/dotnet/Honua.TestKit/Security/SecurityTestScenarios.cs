// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;

namespace Honua.TestKit.Security;

public static class SecurityTestScenarios
{
    public static readonly string[] SqlInjectionPayloads = {
        "'; DROP TABLE users; --",
        "' OR 1=1 --",
        "'; INSERT INTO layers (name) VALUES ('malicious'); --",
        "' UNION SELECT password FROM users --",
        "admin'--",
        "admin' #",
        "admin'/*",
        "' or 1=1#",
        "' or 1=1--",
        "' or 1=1/*",
        ") or '1'='1--",
        ") or ('1'='1--"
    };

    public static readonly string[] XssPayloads = {
        "<script>alert('xss')</script>",
        "<img src=x onerror=alert('xss')>",
        "javascript:alert('xss')",
        "<svg onload=alert('xss')>",
        "'\"><script>alert('xss')</script>",
        "<iframe src=javascript:alert('xss')></iframe>",
        "<body onload=alert('xss')>",
        "<details open ontoggle=alert('xss')>"
    };

    public static readonly string[] PathTraversalPayloads = {
        "../../../etc/passwd",
        "..\\..\\..\\windows\\system32\\config\\sam",
        "%2e%2e%2f%2e%2e%2f%2e%2e%2fetc%2fpasswd",
        "....//....//....//etc/passwd",
        "../../../../../../../../../../etc/passwd%00.jpg",
        "/var/log/apache2/access.log",
        "\\..\\..\\..\\windows\\system32\\drivers\\etc\\hosts"
    };

    public static async Task<SecurityTestResult> TestCql2SqlInjection(
        HttpClient client,
        string endpoint,
        string parameterName = "filter")
    {
        var results = new List<SecurityTestAttempt>();

        foreach (var payload in SqlInjectionPayloads)
        {
            try
            {
                var encodedPayload = Uri.EscapeDataString(payload);
                var url = $"{endpoint}?{parameterName}={encodedPayload}";

                using var response = await client.GetAsync(url);

                var responseContent = await response.Content.ReadAsStringAsync();
                results.Add(new SecurityTestAttempt
                {
                    Payload = payload,
                    StatusCode = response.StatusCode,
                    ResponseContent = responseContent,
                    IsSafe = IsResponseSafe(response.StatusCode, responseContent)
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Request or server transport exceptions indicate a broken or crashing path, not a safe rejection.
                results.Add(new SecurityTestAttempt
                {
                    Payload = payload,
                    Exception = ex,
                    IsSafe = false
                });
            }
        }

        return new SecurityTestResult
        {
            TestType = "SQL Injection",
            Endpoint = endpoint,
            Attempts = results
        };
    }

    public static async Task<SecurityTestResult> TestXssVulnerability(
        HttpClient client,
        string endpoint,
        string parameterName)
    {
        var results = new List<SecurityTestAttempt>();

        foreach (var payload in XssPayloads)
        {
            try
            {
                var encodedPayload = Uri.EscapeDataString(payload);
                var url = $"{endpoint}?{parameterName}={encodedPayload}";

                var response = await client.GetAsync(url);
                var content = await response.Content.ReadAsStringAsync();

                results.Add(new SecurityTestAttempt
                {
                    Payload = payload,
                    StatusCode = response.StatusCode,
                    ResponseContent = content,
                    IsSafe = !content.Contains(payload, StringComparison.OrdinalIgnoreCase)
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Broad catch is intentional: an attack payload can trigger any exception
                // type from the client/server stack, and any exception here is a safe
                // outcome (the payload wasn't reflected).
                results.Add(new SecurityTestAttempt
                {
                    Payload = payload,
                    Exception = ex,
                    IsSafe = true
                });
            }
        }

        return new SecurityTestResult
        {
            TestType = "XSS",
            Endpoint = endpoint,
            Attempts = results
        };
    }

    public static async Task<SecurityTestResult> TestAuthorizationBypass(
        HttpClient client,
        string[] protectedEndpoints,
        Dictionary<string, string>? headers = null)
    {
        var results = new List<SecurityTestAttempt>();

        foreach (var endpoint in protectedEndpoints)
        {
            // Test without authentication
            var response = await client.GetAsync(endpoint);

            results.Add(new SecurityTestAttempt
            {
                Payload = "No authentication",
                StatusCode = response.StatusCode,
                ResponseContent = await response.Content.ReadAsStringAsync(),
                IsSafe = response.StatusCode == HttpStatusCode.Unauthorized ||
                        response.StatusCode == HttpStatusCode.Forbidden
            });

            // Test with malformed headers
            if (headers != null)
            {
                foreach (var header in headers)
                {
                    var malformedValues = new[]
                    {
                        "",
                        "invalid-token",
                        "Bearer ",
                        "Bearer invalid",
                        "../admin",
                        "null",
                        "undefined"
                    };

                    foreach (var value in malformedValues)
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                        request.Headers.Add(header.Key, value);

                        var malformedResponse = await client.SendAsync(request);

                        results.Add(new SecurityTestAttempt
                        {
                            Payload = $"{header.Key}: {value}",
                            StatusCode = malformedResponse.StatusCode,
                            ResponseContent = await malformedResponse.Content.ReadAsStringAsync(),
                            IsSafe = malformedResponse.StatusCode == HttpStatusCode.Unauthorized ||
                                    malformedResponse.StatusCode == HttpStatusCode.Forbidden
                        });
                    }
                }
            }
        }

        return new SecurityTestResult
        {
            TestType = "Authorization Bypass",
            Endpoint = string.Join(", ", protectedEndpoints),
            Attempts = results
        };
    }

    public static async Task<SecurityTestResult> TestCorsConfiguration(
        HttpClient client,
        string endpoint)
    {
        var results = new List<SecurityTestAttempt>();

        var maliciousOrigins = new[]
        {
            "https://evil.com",
            "http://attacker.evil.com",
            "javascript:alert('xss')",
            "data:text/html,<script>alert('xss')</script>",
            "null",
            "*"
        };

        foreach (var origin in maliciousOrigins)
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, endpoint);
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Access-Control-Request-Method", "GET");

            var response = await client.SendAsync(request);
            var responseHeaders = response.Headers.ToString();

            var isSafe = !responseHeaders.Contains("Access-Control-Allow-Origin: *") &&
                        !responseHeaders.Contains($"Access-Control-Allow-Origin: {origin}");

            results.Add(new SecurityTestAttempt
            {
                Payload = origin,
                StatusCode = response.StatusCode,
                ResponseContent = responseHeaders,
                IsSafe = isSafe
            });
        }

        return new SecurityTestResult
        {
            TestType = "CORS Configuration",
            Endpoint = endpoint,
            Attempts = results
        };
    }

    private static readonly string[] LeakedErrorMarkers =
    [
        "NpgsqlException",
        "PostgresException",
        "SqlException",
        "SqliteException",
        "syntax error at or near",
        "unterminated quoted string at or near",
        "ERROR: 42",
        "at Honua.",
        "at Npgsql.",
        "System.Exception",
        "System.InvalidOperationException"
    ];

    private static bool IsResponseSafe(HttpStatusCode statusCode, string responseContent)
    {
        var code = (int)statusCode;
        if (code >= 500 || ContainsLeakedDatabaseOrStackText(responseContent))
        {
            return false;
        }

        if (code is >= 400 and < 500)
        {
            return true;
        }

        return ReadGeoServicesErrorCode(responseContent) is >= 400 and < 500;
    }

    private static bool ContainsLeakedDatabaseOrStackText(string responseContent) =>
        LeakedErrorMarkers.Any(marker => responseContent.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static int? ReadGeoServicesErrorCode(string responseContent)
    {
        var trimmed = responseContent.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] != '{')
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(responseContent);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var codeProp)
                && codeProp.TryGetInt32(out var code))
            {
                return code;
            }

            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public class SecurityTestResult
{
    public string TestType { get; init; } = "";
    public string Endpoint { get; init; } = "";
    public List<SecurityTestAttempt> Attempts { get; init; } = new();

    public bool AllSafe => Attempts.All(a => a.IsSafe);
    public int VulnerableAttempts => Attempts.Count(a => !a.IsSafe);
    public double SafetyScore => Attempts.Count > 0 ? (double)Attempts.Count(a => a.IsSafe) / Attempts.Count : 1.0;
}

public class SecurityTestAttempt
{
    public string Payload { get; init; } = "";
    public HttpStatusCode? StatusCode { get; init; }
    public string ResponseContent { get; init; } = "";
    public Exception? Exception { get; init; }
    public bool IsSafe { get; init; }
}
