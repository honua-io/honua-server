// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Operations.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class AdminApiFailureReasonTests
{
    private const string StatusLine = "Admin API returned 409 (Conflict)";
    private static readonly OperationPolicyContext Approved = new() { ApprovedProposalId = "approved" };

    [UnitTest]
    public void ApprovedChange_NamesTheProblemDetail()
        => Assert.Equal($"{StatusLine}: Layer 'roads' already exists.", Describe(Approved, "Layer 'roads' already exists."));

    [UnitTest]
    public void DirectCall_KeepsTheStatusLine()
        => Assert.Equal($"{StatusLine}.", Describe(new OperationPolicyContext(), "Layer 'roads' already exists."));

    [UnitTheory]
    [InlineData("A role named 'field-crew' already exists.")]
    [InlineData("The metadata snapshot has changed. Refresh and retry.")]
    [InlineData("A network dataset with this id is already registered.")]
    [InlineData("Connection is in use by 3 published layer(s).")]
    [InlineData("Layer 4 not found in service 'city_parcels'.")]
    [InlineData("The current snapshot ETag is required in If-Match.")]
    [InlineData("Change summary must be 1000 characters or fewer.")]
    [InlineData("Conflict review is not supported for this service's data provider.")]
    [InlineData("Deploy operation '0f8fad5b-d9cb-469f-a165-70867728950e' was not found.")]
    [InlineData("Policy abcdefab-abcd-abcd-abcd-abcdefabcdef already exists.")]
    [InlineData("API key not found, expired, or revoked")]
    public void PlainSentence_IsShown(string detail)
        => Assert.Equal($"{StatusLine}: {detail}", Describe(Approved, detail));

    [UnitTheory]
    [InlineData("42P01: relation \"gis.parcels\" does not exist")]
    [InlineData("23505: duplicate row")]
    [InlineData("Failed to connect to 10.0.3.7:5432")]
    [InlineData("Failed to connect to db.internal")]
    [InlineData("Host=db.internal;Username=app;Database=gis")]
    [InlineData("Server=db; Database=gis")]
    [InlineData("Host=db;Password=opaque-value;Username=app")]
    [InlineData("Could not read /var/lib/honua/keys/ring.xml")]
    [InlineData("Could not read C:\\honua\\ring.xml")]
    [InlineData("SELECT owner FROM parcels WHERE ssn = '1' failed")]
    [InlineData("select owner from parcels failed")]
    [InlineData("DELETE FROM parcels failed")]
    [InlineData("api key hk_live_abcdef was refused")]
    [InlineData("The API key 'hk_live_abcdef' was refused")]
    [InlineData("The API key is 'hk_live_abcdef'.")]
    [InlineData("secret: 'abc_def123'")]
    [InlineData("The token qwertyuiopasdf was refused")]
    [InlineData("permission denied for table parcels")]
    [InlineData("drop table parcels failed")]
    [InlineData("Failed to connect to dbprod01 port 5432")]
    [InlineData("An enabled rate-limit policy (0f8fad5b-d9cb-469f-a165-70867728950e) already exists for scope 'role' and key 'viewer'.")]
    [InlineData("{\"apiKey\":\"abcdef\"}")]
    [InlineData("The source https://app:opaque-value@files.example/a?token=opaque-value was refused.")]
    [InlineData("Npgsql.PostgresException: 42P01: relation does not exist")]
    [InlineData("first line\nsecond line")]
    public void DetailThatIsNotAPlainSentence_KeepsTheStatusLine(string detail)
        => Assert.Equal($"{StatusLine}.", Describe(Approved, detail));

    [UnitTest]
    public void LongDetail_IsCut()
        => Assert.InRange(Describe(Approved, string.Join(' ', Enumerable.Repeat("word", 1000))).Length, 500, 560);

    private static string Describe(OperationPolicyContext context, string detail)
        => AdminApiFailureReason.Describe(context, StatusLine, JsonSerializer.Serialize(new { detail }));
}
