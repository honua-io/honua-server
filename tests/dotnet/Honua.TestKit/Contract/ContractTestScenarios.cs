// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Schema;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Honua.TestKit.Contract;

public static class ContractTestScenarios
{
    public static async Task<ContractTestResult> ValidateGeoJsonSchema(
        HttpClient client,
        string endpoint)
    {
        var results = new List<ContractValidation>();

        try
        {
            var response = await client.GetAsync(endpoint);
            var content = await response.Content.ReadAsStringAsync();

            var geoJsonValidation = ValidateGeoJsonStructure(content);
            results.Add(geoJsonValidation);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Broad catch is intentional: reports the failure as a validation result rather
            // than crashing the harness.
            results.Add(new ContractValidation
            {
                TestName = "GeoJSON Schema Validation",
                IsValid = false,
                Errors = new List<string> { ex.Message },
                ActualContent = ""
            });
        }

        return new ContractTestResult
        {
            TestType = "GeoJSON RFC 7946 Validation",
            Validations = results
        };
    }

    public static async Task<ContractTestResult> ValidateHttpSemantics(
        HttpClient client,
        Dictionary<string, HttpSemanticsExpectation> expectations)
    {
        var results = new List<ContractValidation>();

        foreach (var (endpoint, expectation) in expectations)
        {
            try
            {
                var response = await client.SendAsync(expectation.CreateRequest(endpoint));

                var errors = new List<string>();

                // Validate status code
                if (expectation.ExpectedStatusCodes?.Contains(response.StatusCode) == false)
                {
                    errors.Add($"Unexpected status code: {response.StatusCode}");
                }

                // Validate required headers
                if (expectation.RequiredHeaders != null)
                {
                    foreach (var requiredHeader in expectation.RequiredHeaders.Where(h => !HasHeader(response, h)))
                    {
                        errors.Add($"Missing required header: {requiredHeader}");
                    }
                }

                // Validate content type
                if (expectation.ExpectedContentType != null)
                {
                    var actualContentType = response.Content.Headers.ContentType?.MediaType;
                    if (actualContentType != expectation.ExpectedContentType)
                    {
                        errors.Add($"Expected content type {expectation.ExpectedContentType}, got {actualContentType}");
                    }
                }

                results.Add(new ContractValidation
                {
                    TestName = $"HTTP Semantics: {endpoint}",
                    IsValid = errors.Count == 0,
                    Errors = errors,
                    ActualContent = await response.Content.ReadAsStringAsync()
                });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Broad catch is intentional: one endpoint's failure becomes a failed
                // validation entry for that endpoint without aborting the remaining checks.
                results.Add(new ContractValidation
                {
                    TestName = $"HTTP Semantics: {endpoint}",
                    IsValid = false,
                    Errors = new List<string> { ex.Message },
                    ActualContent = ""
                });
            }
        }

        return new ContractTestResult
        {
            TestType = "HTTP Semantics Validation",
            Validations = results
        };
    }

    private static ContractValidation ValidateGeoJsonStructure(string geoJsonContent)
    {
        var errors = new List<string>();

        try
        {
            var jsonDoc = JsonDocument.Parse(geoJsonContent);
            var root = jsonDoc.RootElement;

            // Validate basic GeoJSON structure
            if (!root.TryGetProperty("type", out var typeProperty))
            {
                errors.Add("Missing 'type' property");
            }
            else
            {
                var type = typeProperty.GetString();
                if (type != "FeatureCollection" && type != "Feature")
                {
                    errors.Add($"Invalid type: {type}");
                }

                if (type == "FeatureCollection" &&
                    (!root.TryGetProperty("features", out var features) || !features.ValueKind.Equals(JsonValueKind.Array)))
                {
                    errors.Add("FeatureCollection must have 'features' array");
                }
            }

            // Validate coordinate order (longitude, latitude)
            ValidateCoordinateOrder(root, errors);
        }
        catch (JsonException ex)
        {
            errors.Add($"Invalid JSON: {ex.Message}");
        }

        return new ContractValidation
        {
            TestName = "GeoJSON Structure Validation",
            IsValid = errors.Count == 0,
            Errors = errors,
            ActualContent = geoJsonContent
        };
    }

    private static void ValidateCoordinateOrder(JsonElement element, List<string> errors)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty("coordinates", out var coords) && coords.ValueKind == JsonValueKind.Array)
        {
            foreach (var coord in coords.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Array && c.GetArrayLength() >= 2))
            {
                var lon = coord[0].GetDouble();
                var lat = coord[1].GetDouble();

                if (Math.Abs(lon) > 180 || Math.Abs(lat) > 90)
                {
                    errors.Add($"Invalid coordinates: [{lon}, {lat}] - longitude must be [-180, 180], latitude [-90, 90]");
                }
            }
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                ValidateCoordinateOrder(item, errors);
            }
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                ValidateCoordinateOrder(property.Value, errors);
            }
        }
    }

    private static bool HasHeader(HttpResponseMessage response, string headerName)
    {
        if (IsContentHeader(headerName))
        {
            return response.Content?.Headers.Contains(headerName) == true;
        }

        if (response.Headers.Contains(headerName))
        {
            return true;
        }

        return response.Content?.Headers.Contains(headerName) == true;
    }

    private static bool IsContentHeader(string headerName)
    {
        return _contentHeaders.Contains(headerName);
    }

    private static readonly HashSet<string> _contentHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type",
        "Content-Length",
        "Content-Disposition",
        "Content-Encoding",
        "Content-Language",
        "Content-Location",
        "Content-Range",
        "Last-Modified",
        "Expires"
    };
}

public class ContractTestResult
{
    public string TestType { get; init; } = "";
    public List<ContractValidation> Validations { get; init; } = new();

    public bool AllValid => Validations.All(v => v.IsValid);
    public int FailedValidations => Validations.Count(v => !v.IsValid);
    public double SuccessRate => Validations.Count > 0 ? (double)Validations.Count(v => v.IsValid) / Validations.Count : 1.0;
}

public class ContractValidation
{
    public string TestName { get; set; } = "";
    public bool IsValid { get; init; }
    public List<string> Errors { get; init; } = new();
    public string ActualContent { get; init; } = "";
}

public class ConsumerContract
{
    public string ConsumerName { get; init; } = "";
    public string ExpectedMethod { get; init; } = "GET";
    public string ExpectedPath { get; init; } = "";
    public int ExpectedStatusCode { get; init; } = 200;
    public string ExpectedContentType { get; init; } = "application/json";
    public string ExpectedResponse { get; init; } = "";

    public HttpRequestMessage CreateRequest()
    {
        return new HttpRequestMessage(new HttpMethod(ExpectedMethod), ExpectedPath);
    }
}

public class HttpSemanticsExpectation
{
    public string Method { get; init; } = "GET";
    public List<System.Net.HttpStatusCode>? ExpectedStatusCodes { get; init; }
    public List<string>? RequiredHeaders { get; init; }
    public string? ExpectedContentType { get; init; }
    public Dictionary<string, string>? AdditionalHeaders { get; init; }

    public HttpRequestMessage CreateRequest(string endpoint)
    {
        var request = new HttpRequestMessage(new HttpMethod(Method), endpoint);

        if (AdditionalHeaders != null)
        {
            foreach (var header in AdditionalHeaders)
            {
                request.Headers.Add(header.Key, header.Value);
            }
        }

        return request;
    }
}
