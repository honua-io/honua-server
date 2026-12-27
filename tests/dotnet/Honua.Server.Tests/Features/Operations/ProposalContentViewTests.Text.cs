// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.OperationsToolset;

// The texts of a proposal: names, addresses, plan lines and characters.
public sealed partial class ProposalContentViewTests
{
    [UnitTheory]
    [InlineData("Password = c2VjcmV0", "Password = [REDACTED]")]
    [InlineData("https://tiles.example/1.png?key=c2VjcmV0", "https://tiles.example/1.png?key=[REDACTED]")]
    [InlineData("https://tiles.example/1.png?size=2&amp;subscription-key=c2VjcmV0", "https://tiles.example/1.png?size=2&amp;subscription-key=[REDACTED]")]
    [InlineData("https://files.example/rows.csv?X-Amz-Date=20260101&X-Amz-Signature=c2VjcmV0", "https://files.example/rows.csv?X-Amz-Date=20260101&X-Amz-Signature=[REDACTED]")]
    [InlineData("Authorization: Bearer c2VjcmV0", "Authorization: Bearer [REDACTED]")]
    [InlineData("Bearer c2VjcmV0==", "Bearer [REDACTED]")]
    [InlineData("Use eyJhbGciOiJub25lIn0.c2VjcmV0.c2ln here", "Use [REDACTED] here")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nc2VjcmV0\n-----END RSA PRIVATE KEY-----", "-----BEGIN RSA PRIVATE KEY-----[REDACTED]-----END RSA PRIVATE KEY-----")]
    public void Of_CredentialInACommonForm_ReplacesOnlyItsValue(string label, string expected)
    {
        var view = ViewOf(new { label });

        Property(view, "label").Should().Be(expected);
        view.ReplacedValues.Should().Be(1);
        view.Refusal.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("secretKey")]
    [InlineData("MINIO_SECRET_KEY")]
    [InlineData("privateKeyPem")]
    [InlineData("apiKeyV2")]
    [InlineData("passphrase")]
    public void Of_NameOfACredential_ReplacesItsValue(string name)
        => Property(ViewOf(new Dictionary<string, string> { [name] = "green river stone" }), name).Should().Be("[REDACTED]");

    [UnitTheory]
    [InlineData("postgres://reader:Winter#2026@db.example/parcels")]
    [InlineData("postgres://reader:Winter?2026@db.example/parcels")]
    [InlineData("postgres://reader:Winter/2026@db.example/parcels")]
    [InlineData("-----BEGIN PRIVATE KEY-----\nWinter")]
    [InlineData("Bearer Winter2026 for two sites")]
    public void Of_CredentialInAnUnclearForm_IsNotShownInFull(string label)
    {
        var view = ViewOf(new { label });

        Property(view, "label").Should().EndWith("[REDACTED]").And.NotContain("Winter");
        view.Refusal.Should().Contain("with each credential in a field of its own");
    }

    [UnitTheory]
    [InlineData("https://tiles.example:8443/{z}/{x}/{y}@2x.png")]
    [InlineData("https://tiles.example:8443/layers/7?size=2")]
    [InlineData("The bearer token is read from the vault")]
    [InlineData("Parcels2026")]
    [InlineData("""{"inputTokens":512,"max-tokens":4096}""")]
    public void Of_ReadableText_IsShownAsItWasWritten(string label)
    {
        var view = ViewOf(new { label });

        Property(view, "label").Should().Be(label);
        view.ReplacedValues.Should().Be(0);
        view.Refusal.Should().BeNull();
    }

    [UnitTest]
    public void Of_LongLowerCaseToken_IsReplaced()
    {
        const string token = "q7x2m9k4w8r3t6z1p5v0n7c2j9h4f8d3s6g1b5y0a7l2e9u4";

        Property(ViewOf(new { setting = token }), "setting").Should().Be("[REDACTED]");
    }

    [UnitTheory]
    [InlineData("table")]
    [InlineData("schema")]
    [InlineData("column")]
    [InlineData("bucket")]
    [InlineData("objectKey")]
    public void Of_NameInAStore_IsShown(string name)
    {
        const string target = "parcels_import_7c9e6679742540de944be07fc1f90ae7";

        Property(ViewOf(new Dictionary<string, string> { [name] = target }), name).Should().Be(target);
    }

    [UnitTest]
    public void Of_CredentialFieldThatCannotBeRead_GivesNoSizeOrDigest()
    {
        var view = ViewOf(new { password = """{"first":""" });

        Property(view, "password").Should().Be("[REDACTED]");
        view.Refusal.Should().Contain("with its content as valid JSON");
    }

    [UnitTheory]
    [InlineData('\u202E')]
    [InlineData('\u2066')]
    [InlineData('\u200B')]
    [InlineData('\u200E')]
    [InlineData('\u061C')]
    [InlineData('\u00AD')]
    public void Of_CharacterWithoutAShape_IsWrittenAsItsCode(char character)
    {
        var code = $"\\u{(int)character:X4}";
        var proposal = ReviewedProposal.With(JsonSerializer.Serialize(new Dictionary<string, string> { ["title" + character] = "token=a b" + character }));
        proposal = proposal with { Plan = proposal.Plan with { Summary = "Sites" + character, Diff = ["param.title: Sites" + character] } };

        var view = ProposalContentView.Of(proposal);

        view.ExecutionPayload.Should().Contain(code).And.NotContain(character.ToString());
        view.Summary.Should().Be("Sites" + code);
        view.Diff.Should().Equal("param.title: Sites" + code);
        view.Refusal.Should().Contain("title" + code).And.NotContain(character.ToString());
    }

    [UnitTest]
    public void Of_LineBreakInAPlanValue_IsWrittenAsItsCode()
        => ViewOfPlan(new OperationProposalPlan { Diff = ["param.title: Sites\ntarget: roads"] }).Diff.Should().Equal(@"param.title: Sites\u000Atarget: roads");

    [UnitTheory]
    [InlineData("param.apiKey: c2VjcmV0", "param.apiKey: [REDACTED]")]
    [InlineData("password: \"c2VjcmV0\"", "password: \"[REDACTED]\"")]
    [InlineData("""param.store: {"clientSecret":"c2VjcmV0","size":2}""", """param.store: {"clientSecret":"[REDACTED]","size":2}""")]
    [InlineData("param.DATABASE_URL: postgres://reader:c2VjcmV0@db.example/parcels", "param.DATABASE_URL: postgres://reader:[REDACTED]@db.example/parcels")]
    public void Of_CredentialInAPlanLine_ReplacesOnlyItsValue(string line, string expected)
    {
        var view = ViewOfPlan(new OperationProposalPlan { Diff = [line], DryRun = [line] });

        view.Diff.Should().Equal(expected);
        view.DryRun.Should().Equal(expected);
        view.ReplacedValues.Should().Be(1);
    }

    [UnitTheory]
    [InlineData("param.apiToken: [REDACTED]")]
    [InlineData("password: [redacted]")]
    [InlineData("param.maxTokens: 4096")]
    [InlineData("table: \"parcels_import_7c9e6679742540de944be07fc1f90ae7\"")]
    [InlineData("""param.style: { "size": 2 }""")]
    public void Of_PlanLineWithoutACredentialValue_IsShownAsItWasWritten(string line)
    {
        var view = ViewOfPlan(new OperationProposalPlan { Diff = [line] });

        view.Diff.Should().Equal(line);
        view.ReplacedValues.Should().Be(0);
        view.Refusal.Should().BeNull();
    }

    [UnitTest]
    public void Of_ToolCallOfAnAgent_RefersToThePayloadForItsArguments()
    {
        var proposal = ReviewedProposal.With("""{"arguments":"{\"size\":2}"}""") with { OperationId = McpApprovedToolCall.OperationId };
        proposal = proposal with { Plan = proposal.Plan with { Diff = ["tool: honua_publish_map", """arguments: {"size":2}"""] } };

        var view = ProposalContentView.Of(proposal);

        view.Diff.Should().Equal("tool: honua_publish_map", "arguments: shown in executionPayload");
        view.DiffWithoutExecutionPayload.Should().Equal("tool: honua_publish_map", """arguments: {"size":2}""");
    }

    [UnitTest]
    public void Of_ToolCallOfAnAgentWithoutInlineData_DiffWithoutExecutionPayloadKeepsDigestAndRedactsCredentials()
    {
        var args = """{"format":"csv","data":"[14 bytes in all, sha256 deadbeef; a full administrator can open the content]","apiKey":"secret-value"}""";
        var proposal = ReviewedProposal.With(JsonSerializer.Serialize(new { toolName = "honua_ingest_dataset", arguments = args })) with
        {
            OperationId = McpApprovedToolCall.OperationId,
        };
        proposal = proposal with { Plan = proposal.Plan with { Diff = ["tool: honua_ingest_dataset", $"arguments: {args}"] } };

        var view = ProposalContentView.Of(proposal);

        view.Diff.Should().Equal("tool: honua_ingest_dataset", "arguments: shown in executionPayload");
        view.DiffWithoutExecutionPayload[1].Should()
            .Contain("sha256 deadbeef")
            .And.Contain("a full administrator can open the content")
            .And.Contain("[REDACTED]")
            .And.NotContain("secret-value");
    }

    [UnitTest]
    public void Of_SummaryThatIsTheReasonOfTheRequester_SaysSo()
    {
        var proposal = ReviewedProposal.With("""{"size":2}""") with { Audit = new OperationAuditInfo { Reason = "Larger labels" } };
        proposal = proposal with { Plan = proposal.Plan with { Summary = "Larger labels" } };

        ProposalContentView.Of(proposal).Summary.Should().Be("Reason given by the requester: Larger labels");
    }

    [UnitTest]
    public void Of_TextThatIsHalfACharacter_IsNotShownInFull()
        => ViewOfPayload("""{"title":"\ud800"}""").Refusal.Should().StartWith("This proposal cannot be approved: ");

    [UnitTest]
    public void Of_DeeplyNestedChange_IsNotShownInFull()
        => ViewOfPayload(new string('[', 5000) + new string(']', 5000)).Refusal.Should().StartWith("This proposal cannot be approved: ");

    [UnitTheory]
    [InlineData("token=a;", " ")]
    [InlineData("token=a", " ")]
    [InlineData("https://tiles.example/?token=a;", "a ")]
    [InlineData("", "key=&")]
    [InlineData("", "keykey")]
    [InlineData("", "eyJ")]
    [InlineData("", "eyJa.")]
    [InlineData("", "://a:1/")]
    [InlineData("", "-----BEGIN PRIVATE KEY-----")]
    [InlineData("", "bearer ")]
    [InlineData("", "password ")]
    [InlineData("[", "{ ")]
    public void Of_LongText_IsReadInTime(string start, string repeated)
    {
        var label = start + string.Concat(Enumerable.Repeat(repeated, 200_000 / repeated.Length)) + "size";
        var watch = Stopwatch.StartNew();

        ViewOf(new Dictionary<string, string> { ["label"] = label, [label] = "Sites" });

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [UnitTheory]
    [InlineData("max_secret_tokens")]
    [InlineData("input_api_tokens")]
    [InlineData("output_access_tokens")]
    [InlineData("total_refresh_tokens")]
    [InlineData("minAuthTokens")]
    public void Of_CredentialTokenCountLikeName_ReplacesItsValue(string name)
        => Property(ViewOf(new Dictionary<string, string> { [name] = "green river stone" }), name).Should().Be("[REDACTED]");

    [UnitTheory]
    [InlineData("maxTokens")]
    [InlineData("min_tokens")]
    [InlineData("total-tokens")]
    [InlineData("inputTokens")]
    [InlineData("output_tokens")]
    public void Of_TokenCountName_IsShownAsItWasWritten(string name)
        => JsonSerializer.Deserialize<JsonElement>(ViewOf(new Dictionary<string, int> { [name] = 256 }).ExecutionPayload!)
            .GetProperty(name).GetInt32().Should().Be(256);

    [UnitTest]
    public void Of_RepeatedOpaqueValue_IsReplacedInPlanLinesAndSummaryOf()
    {
        var token = OpaqueText(48);
        var proposal = ReviewedProposal.With(JsonSerializer.Serialize(new { setting = token }));
        proposal = proposal with
        {
            Plan = proposal.Plan with
            {
                Summary = $"Set to {token}",
                Diff = [$"param.note: Set to {token}", $$"""param.store: {"note":"Set to {{token}}"}"""],
                DryRun = [$"param.note: Set to {token}"],
            },
        };

        var view = ProposalContentView.Of(proposal);

        view.Summary.Should().Be("Set to [REDACTED]");
        ProposalContentView.SummaryOf(proposal).Should().Be("Set to [REDACTED]");
        view.Diff.Should().Equal("param.note: Set to [REDACTED]", """param.store: {"note":"Set to [REDACTED]"}""");
        view.DryRun.Should().Equal("param.note: Set to [REDACTED]");
        view.ReplacedValues.Should().Be(1);
    }

    [UnitTest]
    public void Of_DryRunNonSettingLineNotShown_NamesDryRunField()
    {
        var view = ViewOfPlan(new OperationProposalPlan { DryRun = ["token=first second"] });

        view.Refusal.Should().Contain("\"dryRun\"").And.NotContain("\"diff\"");
    }

    [UnitTest]
    public void Of_TargetFieldMatching_IsCaseInsensitive()
    {
        var target = OpaqueText(45);
        var view = ProposalContentView.Of(ReviewedProposal.With(JsonSerializer.Serialize(new { KEY = target })) with { OperationId = "admin.import.upload-object" });

        Property(view, "KEY").Should().Be(target);
        view.ReplacedValues.Should().Be(0);
    }

    [UnitTest]
    public void IsMarker_OmittedRedactionMarker_ReturnsTrue()
        => CredentialText.IsMarker("[REDACTED: omitted]").Should().BeTrue();

    [UnitTest]
    public void Of_PngWithNonZeroLengthIend_IsNotShownInFull()
    {
        var png = Convert.FromBase64String(Png);
        byte[] badIend = [.. png[..^12], 0, 0, 0, 4, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82, 1, 2, 3, 4];

        ViewOf(new { contentType = "image/png", imageData = Convert.ToBase64String(badIend) })
            .Refusal.Should().StartWith("This proposal cannot be approved: ");
    }

    private static ProposalContentView ViewOfPlan(OperationProposalPlan plan)
        => ProposalContentView.Of(ReviewedProposal.With("{}") with { Plan = plan });
}
