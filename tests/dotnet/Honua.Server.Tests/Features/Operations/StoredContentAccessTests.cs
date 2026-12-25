// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.OperationsToolset;

// A feature value kept in a stored request, result or message, and the id of a public link, are part of a full administrator's view.
[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.OperationsProgress)]
public sealed class StoredContentAccessTests
{
    private const string Conflicts = $"/api/v1/admin/services/{WebAppFixture.TestServiceId}/replicas/{{replica}}/conflicts";

    // What a full administrator reads on each route, and the status that another admin key gets there.
    private static readonly Answer[] Answers =
    [
        new("/api/v1/admin/proposals/{proposal}", HttpStatusCode.OK, "proposed-import"),
        new("/api/v1/operations/handles/{handle}", HttpStatusCode.OK, "operation-result"),
        new("/api/v1/admin/jobs", HttpStatusCode.OK, "import-job"),
        new("/api/v1/admin/jobs/{job}", HttpStatusCode.OK, "import-job"),
        new("/api/v1/admin/jobs/{job}/diagnostics", HttpStatusCode.OK, "import-job"),
        new("/api/v1/admin/operations/{job}", HttpStatusCode.OK, "import-job"),
        new("/api/v1/admin/import/jobs/{job}", HttpStatusCode.OK, "import-job"),
        new("/api/v1/admin/import/reports/{report}/rows", HttpStatusCode.OK, "import-report"),
        new("/api/v1/admin/import/reports/{report}/rejected-rows", HttpStatusCode.Forbidden, "import-report"),
        new("/api/v1/admin/feature-events/replay?cursor=0&limit=1000", HttpStatusCode.Forbidden, "feature-event"),
        new(Conflicts + "/{conflict}", HttpStatusCode.Forbidden, "replica-conflict"),
        new("/api/v1/console/publications", HttpStatusCode.OK, "publication-link"),
        new("/api/v1/console/publications/{publication}", HttpStatusCode.OK, "publication-link"),
        new("/api/v1/console/publications/{publication}/versions/{publicationVersion}", HttpStatusCode.OK, "publication-link"),
    ];

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/proposals/{id}")]
    [Endpoint("GET /api/v1/operations/handles/{handleId}")]
    [Endpoint("GET /api/v1/admin/jobs/{jobId}")]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}/rows")]
    [Endpoint("GET /api/v1/console/publications/{publicationId}")]
    public async Task StoredValue_IsForAFullAdministrator()
    {
        await using var host = await AgentJourneyHost.StartAsync();
        using var admin = host.Fixture.CreateAdminClient();
        var content = new StoredContent(host, admin);
        await content.SeedAsync();
        using var reader = await HumanApprovedOperation.CreateKeyClientAsync(host.Fixture, ["admin:read"]);
        using var approver = await HumanApprovedOperation.CreateKeyClientAsync(host.Fixture, ["admin:approve"]);
        using var member = await HumanApprovedOperation.CreateKeyClientAsync(host.Fixture, ["read:other/0"]);
        using var anonymous = host.Fixture.CreateClient();
        var differences = new List<string>();

        foreach (var (answer, store) in Answers.SelectMany(static answer => answer.Stores.Select(store => (answer, store))))
        {
            var record = content.Records.Single(record => record.Store == store);
            var path = record.Fill(answer.Route);
            differences.AddRange(await CompareAsync(admin, path, new Expected(HttpStatusCode.OK, [record])));
            differences.AddRange(await CompareAsync(reader, path, new Expected(answer.OtherAdminKey, [])));
            differences.AddRange(await CompareAsync(approver, path, new Expected(answer.OtherAdminKey, [])));
            differences.AddRange(await CompareAsync(member, path, new Expected(HttpStatusCode.Forbidden, [])));
            differences.AddRange(await CompareAsync(anonymous, path, new Expected(HttpStatusCode.Unauthorized, [])));
        }

        string.Join('\n', differences).Should().BeEmpty();

        async Task<IEnumerable<string>> CompareAsync(HttpClient caller, string path, Expected expected)
        {
            using var response = await caller.GetAsync(path);
            var body = await response.Content.ReadAsStringAsync();
            var shown = content.Records.Where(record => record.IsIn(body)).ToArray();
            var agrees = response.StatusCode == expected.Status
                && (expected.Shown.Length == 0 ? shown.Length == 0 : expected.Shown.All(shown.Contains));
            return agrees ? [] : [$"{path}: {response.StatusCode} with [{string.Join(',', shown.Select(static record => record.Store))}], expected {expected.Status} with [{string.Join(',', expected.Shown.Select(static record => record.Store))}]"];
        }
    }

    private sealed record Answer(string Route, HttpStatusCode OtherAdminKey, params string[] Stores);

    private sealed record Expected(HttpStatusCode Status, StoredRecord[] Shown);
}
