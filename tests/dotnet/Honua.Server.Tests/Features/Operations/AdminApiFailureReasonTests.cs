// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Models;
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
    [InlineData("The metadata snapshot has changed. Refresh and retry.")]
    [InlineData("A network dataset with this id is already registered.")]
    [InlineData("The current snapshot ETag is required in If-Match.")]
    [InlineData("Change summary must be 1000 characters or fewer.")]
    [InlineData("Conflict review is not supported for this service's data provider.")]
    [InlineData("Deploy operation '0f8fad5b-d9cb-469f-a165-70867728950e' was not found.")]
    [InlineData("Policy abcdefab-abcd-abcd-abcd-abcdefabcdef already exists.")]
    [InlineData("Table name is required")]
    [InlineData("The key's owner was not found.")]
    public void ProblemDetail_IsShown(string detail)
        => Assert.Equal($"{StatusLine}: {detail}", Describe(Approved, detail));

    [UnitTheory]
    [InlineData("Connection is in use by 3 published layer(s).")]
    [InlineData("Layer 4 not found in service 'city_parcels'.")]
    [InlineData("A role named 'field-crew' already exists.")]
    [InlineData("Connection is in use by services")]
    [InlineData("Service 'city_parcels' not found.")]
    [InlineData("The catalog was updated concurrently. Retry the request.")]
    [InlineData("Primary key must be an integer column.")]
    [InlineData("API key not found, expired, or revoked")]
    [InlineData("Table 'honua_data.imported_hydrants' is used by Layer 'hydrants' (id 2). Delete those Layers first.")]
    [InlineData("Table 'gis.wells' is still used by view or table 'gis.wells_view'. Remove those database objects first.")]
    [InlineData("An RLS policy for role '*', service '*', layer '*', attribute 'category', claim 'category' already exists.")]
    [InlineData("A field-mask policy for role '*', service '*', layer '*', attribute 'description' already exists.")]
    public void FailureEnvelopeMessage_IsShown(string message)
        => Assert.Equal($"{StatusLine}: {message}", DescribeAnswer(ApiResponse<object>.Failure(message)));

    [UnitTheory]
    [InlineData("GlobalIdField must reference a declared UUID field.")]
    [InlineData("Exactly one of ReleasePackageId or ReleasePackage is required.")]
    public void RefusalWithAParameterSuffix_IsShownWithoutTheSuffix(string refusal)
        => Assert.Equal($"{StatusLine}: {refusal}", DescribeAnswer(ApiResponse<object>.Failure($"{refusal} (Parameter 'patch')")));

    [UnitTest]
    public void MessageOfAnAnswerThatIsNotAFailure_KeepsTheStatusLine()
        => Assert.Equal($"{StatusLine}.", DescribeAnswer(ApiResponse<object>.SuccessWithMessage("Connection is in use by services")));

    [UnitTheory]
    [InlineData("42P01: relation \"gis.parcels\" does not exist")]
    [InlineData("23505: duplicate row")]
    [InlineData("Failed to connect to 10.0.3.7:5432")]
    [InlineData("Failed to connect to db.internal")]
    [InlineData("Failed to connect to 'db.internal'")]
    [InlineData("Table of host 'db.internal' was not found.")]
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
    [InlineData("secret:'abc_def123'")]
    [InlineData("The credential for crew: 'abc_def123'")]
    [InlineData("The token qwertyuiopasdf was refused")]
    [InlineData("permission denied for table parcels")]
    [InlineData("drop table parcels failed")]
    [InlineData("Failed to connect to dbprod01 port 5432")]
    [InlineData("An enabled rate-limit policy (0f8fad5b-d9cb-469f-a165-70867728950e) already exists for scope 'role' and key 'viewer'.")]
    [InlineData("{\"apiKey\":\"abcdef\"}")]
    [InlineData("The source https://app:opaque-value@files.example/a?token=opaque-value was refused.")]
    [InlineData("Npgsql.PostgresException: 42P01: relation does not exist")]
    [InlineData("first line\nsecond line")]
    [InlineData("create table parcels failed")]
    [InlineData("alter table parcels failed")]
    [InlineData("truncate table parcels failed")]
    [InlineData("Value cannot be null. (Parameter 'graph')")]
    [InlineData("The value cannot be an empty string. (Parameter 'name')")]
    [InlineData("The value cannot be an empty string or composed entirely of whitespace. (Parameter 'name')")]
    [InlineData("Specified argument was out of the range of valid values. (Parameter 'index')")]
    [InlineData("Index was out of range. Must be non-negative and less than the size of the collection. (Parameter 'index')")]
    [InlineData("Value does not fall within the expected range.")]
    public void TextThatIsNotAPlainSentence_KeepsTheStatusLine(string text)
    {
        Assert.Equal($"{StatusLine}.", Describe(Approved, text));
        Assert.Equal($"{StatusLine}.", DescribeAnswer(ApiResponse<object>.Failure(text)));
    }

    [UnitTheory]
    [InlineData(typeof(AdminApiFailureReason))]
    [InlineData(typeof(DiagnosticTextRedactor))]
    [InlineData(typeof(CredentialPathRedaction))]
    public void RefusalTextPatterns_DependOnTheTextAndNotOnTheClock(Type owner)
    {
        var patterns = owner.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(method => method.ReturnType == typeof(Regex))
            .Select(method => (Regex)method.Invoke(null, null)!)
            .ToArray();

        Assert.NotEmpty(patterns);
        Assert.All(patterns, pattern =>
        {
            Assert.True(pattern.Options.HasFlag(RegexOptions.NonBacktracking), pattern.ToString());
            Assert.Equal(Regex.InfiniteMatchTimeout, pattern.MatchTimeout);
        });
    }

    [UnitTest]
    public void TextAtTheLimit_IsShown()
    {
        var text = SentenceOfLength(500);

        Assert.Equal($"{StatusLine}: {text}", Describe(Approved, text));
    }

    [UnitTest]
    public void TextOverTheLimit_KeepsTheStatusLine()
        => Assert.Equal($"{StatusLine}.", Describe(Approved, SentenceOfLength(505)));

    private static string SentenceOfLength(int length)
        => string.Concat(Enumerable.Repeat("word ", length / 5))[..^1] + ".";

    private static string Describe(OperationPolicyContext context, string detail)
        => AdminApiFailureReason.Describe(context, StatusLine, JsonSerializer.Serialize(new { detail }));

    private static string DescribeAnswer(ApiResponse<object> answer)
        => AdminApiFailureReason.Describe(Approved, StatusLine, JsonSerializer.Serialize(answer));
}
