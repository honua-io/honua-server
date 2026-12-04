// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using FluentAssertions;

namespace Honua.Server.Tests.Import;

// The problem body a synchronous import answers with when it does not complete.
internal sealed record ImportFailureBody
{
    [JsonPropertyName("status")]
    public int Status { get; init; }

    [JsonPropertyName("detail")]
    public string Detail { get; init; } = string.Empty;

    [JsonPropertyName("code")]
    public string? Code { get; init; }

    [JsonPropertyName("errors")]
    public IReadOnlyList<ImportFailureDetail> Errors { get; init; } = [];

    public IEnumerable<string> Warnings
        => Errors.Where(error => error.Code == "import.warning").Select(error => error.Message);

    public static async Task<ImportFailureBody> ReadAsync(HttpResponseMessage response, HttpStatusCode expectedStatus)
    {
        ArgumentNullException.ThrowIfNull(response);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expectedStatus, text);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        var body = await response.Content.ReadFromJsonAsync<ImportFailureBody>();
        body.Should().NotBeNull();
        return body!;
    }
}
