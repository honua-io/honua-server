// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.Assets;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Assets;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class WorkProgrammeEndpointsTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /api/v1/admin/work-programmes/preview")]
    public async Task PreviewSchedule_ValidDueDateSchedule_ReturnsCyclesAndNoStoreHeader()
    {
        var request = NewPreviewRequest(WorkProgrammeMode.DueDate);

        using var response = await _fixture.Client.PostAsJsonAsync(
            "/api/v1/admin/work-programmes/preview",
            request,
            AssetsJsonContext.Default.WorkProgrammePreviewRequest);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var preview = await response.Content.ReadFromJsonAsync(AssetsJsonContext.Default.WorkProgrammePreview);
        preview.Should().NotBeNull();
        preview!.Truncated.Should().BeTrue();
        preview.ScheduledCycles.Select(c => c.CycleKey).Should().Equal("due:2026-01-01", "due:2026-01-08");
        preview.Warnings.Should().ContainSingle();
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /api/v1/admin/work-programmes/preview")]
    public async Task PreviewSchedule_InvalidWindowOrCompletionMode_ReturnsValidationErrors()
    {
        var invalid = NewPreviewRequest(WorkProgrammeMode.Completion) with
        {
            EndUtc = new DateTimeOffset(2025, 12, 31, 0, 0, 0, TimeSpan.Zero),
            MaxCycles = 0,
        };

        using var response = await _fixture.Client.PostAsJsonAsync(
            "/api/v1/admin/work-programmes/preview",
            invalid,
            AssetsJsonContext.Default.WorkProgrammePreviewRequest);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await AssetTestData.ReadJsonAsync(response);
        var fields = body["errors"]!.AsArray().Select(e => e!["field"]!.GetValue<string>()).ToArray();
        fields.Should().Contain(["endUtc", "maxCycles", "mode"]);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /api/v1/admin/work-programmes/preview")]
    public async Task PreviewSchedule_InvalidJsonBody_ReturnsBadRequest()
    {
        using var content = new StringContent("{not-json", System.Text.Encoding.UTF8, "application/json");
        using var response = await _fixture.Client.PostAsync("/api/v1/admin/work-programmes/preview", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static WorkProgrammePreviewRequest NewPreviewRequest(string mode) => new()
    {
        Schedule = new WorkProgrammeSchedule
        {
            Interval = 1,
            Unit = WorkProgrammeUnit.Weeks,
            Mode = mode,
            CatchUpPolicy = WorkProgrammeCatchUpPolicy.Preview,
            AnchorDate = new DateOnly(2026, 1, 1),
            DueTimeOfDay = new TimeOnly(9, 0),
            TimeZoneId = "UTC",
        },
        StartUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
        EndUtc = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero),
        MaxCycles = 2,
    };
}
