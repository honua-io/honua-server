// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed partial class ProposalContentViewTests
{
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    private const string Jpeg = "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAFA3PEY8MlBGQUZaVVBfeMiCeG5uePWvuZHI////////////////////////////////////////////////////wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAABP/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AE//Z";

    private const string Gif = "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";

    [UnitTheory]
    [InlineData("token=c2VjcmV0", "token=[REDACTED]")]
    [InlineData("https://tiles.example/{z}/{x}/{y}.png?token=c2VjcmV0&style=dark", "https://tiles.example/{z}/{x}/{y}.png?token=[REDACTED]&style=dark")]
    [InlineData("See https://maps.example/?sig=c2VjcmV0 for details", "See https://maps.example/?sig=[REDACTED] for details")]
    [InlineData("Host=db;Password=c2VjcmV0;Database=parcels", "Host=db;Password=[REDACTED];Database=parcels")]
    [InlineData("https://reader:c2VjcmV0@files.example/rows.csv", "https://reader:[REDACTED]@files.example/rows.csv")]
    [InlineData("https://c2VjcmV0@files.example/rows.csv", "https://[REDACTED]@files.example/rows.csv")]
    [InlineData("<Literal>https://a.example/?token=c2VjcmV0&amp;size=2</Literal>", "<Literal>https://a.example/?token=[REDACTED]&amp;size=2</Literal>")]
    [InlineData("<Label token=\"c2VjcmV0\"><Fill>#ff0000</Fill></Label>", "<Label token=\"[REDACTED]\"><Fill>#ff0000</Fill></Label>")]
    public void Of_CredentialInAText_ReplacesOnlyItsValue(string label, string expected)
    {
        var view = ViewOf(new { label });

        Property(view, "label").Should().Be(expected);
        view.ReplacedValues.Should().Be(1);
        view.Refusal.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("token={\"size\":2}")]
    [InlineData("token=first then a longer sentence")]
    [InlineData("token=first|size:2")]
    [InlineData("Password=first&second;Database=parcels")]
    [InlineData("token=\"first, size: 2")]
    [InlineData("https://tiles.example/token=first/layers/7")]
    [InlineData("https://reader:first@second@files.example/rows.csv")]
    public void Of_CredentialWithoutAClearEnd_IsNotShownInFull(string label)
    {
        var view = ViewOf(new { label });

        Property(view, "label").Should().EndWith("[REDACTED]").And.NotContain("first");
        view.Refusal.Should().StartWith("This proposal cannot be approved: ");
    }

    [UnitTheory]
    [InlineData("""{"title":"Sites","title":"Closed"}""")]
    [InlineData("""{"title":"Sites" """)]
    public void Of_DocumentThatHasNoSingleReading_IsNotShownInFull(string body)
    {
        ViewOf(new { body }).Refusal.Should().StartWith("This proposal cannot be approved: ");
    }

    [UnitTest]
    public void Of_DocumentInsideAText_ShowsEverySettingButTheCredentials()
    {
        var body = JsonSerializer.Serialize(new { title = "Sites", clientSecret = "c2VjcmV0", links = new[] { "https://a.example/?token=c2VjcmV0" } });

        var view = ViewOf(new { body });

        Property(view, "body").Should().Be("""{"title":"Sites","clientSecret":"[REDACTED]","links":["https://a.example/?token=[REDACTED]"]}""");
        view.ReplacedValues.Should().Be(2);
        view.Refusal.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("""{"title":"Owner's sites","tokenLifetimeMinutes":15,"secretType":"vault","tokenEndpoint":"https://id.example/token"}""")]
    [InlineData("{name} is [REDACTED] by its owner")]
    [InlineData("""{"password":"","apiKey":"[REDACTED]"}""")]
    [InlineData("https://maps.example/?token=&style=dark")]
    [InlineData("ParcelBoundaries2026/ZoningDistricts2026/layers/17")]
    public void Of_TextWithoutACredentialValue_IsShownAsItWasWritten(string body)
    {
        var view = ViewOf(new { body });

        Property(view, "body").Should().Be(body);
        view.ReplacedValues.Should().Be(0);
        view.Refusal.Should().BeNull();
    }

    [UnitTest]
    public void Of_ValuesUnderACredentialName_KeepTheirNames()
    {
        var view = ViewOfPayload("""{"credentials":{"user":"reader","active":true},"apiKeys":["c2VjcmV0"]}""");

        view.ExecutionPayload.Should().Be("""{"credentials":{"user":"[REDACTED]","active":true},"apiKeys":["[REDACTED]"]}""");
        view.ReplacedValues.Should().Be(2);
    }

    [UnitTheory]
    [InlineData("""{"maxTokens":4096,"tokenLifetimeMinutes":15,"tokenPolicy":"rotate-daily","secretRequired":true}""")]
    [InlineData("""{"credentials":{"active":true},"password":""}""")]
    public void Of_SettingAboutACredential_IsShown(string body)
    {
        Property(ViewOf(new { body }), "body").Should().Be(body);
    }

    [UnitTest]
    public void Of_NumericPassword_IsReplaced()
    {
        var view = ViewOfPayload("""{"password":12345}""");

        view.ExecutionPayload.Should().Be("""{"password":"[REDACTED]"}""");
        view.ReplacedValues.Should().Be(1);
    }

    [UnitTheory]
    [InlineData("serviceName")]
    [InlineData("connectionId")]
    public void Of_OpaqueNameOfATarget_IsShown(string name)
    {
        var view = ViewOf(new Dictionary<string, string> { [name] = OpaqueText(45) });

        Property(view, name).Should().Be(OpaqueText(45));
        view.ReplacedValues.Should().Be(0);
        view.Refusal.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("setting")]
    [InlineData("key")]
    public void Of_OpaqueValue_IsReplacedAsACredential(string name)
    {
        var view = ViewOf(new Dictionary<string, string> { [name] = OpaqueText(45) });

        Property(view, name).Should().Be("[REDACTED]");
        view.ReplacedValues.Should().Be(1);
        view.Refusal.Should().BeNull();
    }

    [UnitTest]
    public void Of_OpaqueContentLongerThanACredential_IsNotShownInFull()
        => ViewOf(new { setting = OpaqueText(300) }).Refusal.Should().StartWith("This proposal cannot be approved: ");

    [UnitTest]
    public void Of_TargetWithACredential_IsNotShownInFull()
        => ViewOf(new { serviceName = "token=c2VjcmV0" }).Refusal.Should().StartWith("This proposal cannot be approved: ");

    [UnitTheory]
    [InlineData("image/png", Png)]
    [InlineData("image/jpeg", Jpeg)]
    [InlineData("image/gif", Gif)]
    public void Of_PictureOfAStyle_IsNamedByTypeSizeAndDigest(string contentType, string imageData)
    {
        var proposal = ReviewedProposal.With(JsonSerializer.Serialize(new { symbol = new { contentType, imageData }, icon = $"data:{contentType};base64,{imageData}" }));

        var view = ProposalContentView.Of(proposal);

        view.ExecutionPayload.Should().Contain($"[picture {contentType}, ").And.NotContain(imageData);
        view.Warnings.Should().Equal("2 pictures are not shown.");
        view.Refusal.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("image/jpeg", Png)]
    [InlineData("image/png", "iVBORw0KGgpUaGUgdGV4dCBhZnRlciBhIHNpZ25hdHVyZQ==")]
    [InlineData("image/png", "iVBORw0KGgo not base64")]
    [InlineData("image/svg+xml", "PHN2Zy8+")]
    [InlineData("image/bmp", "Qk0eAAAA")]
    public void Of_PictureFieldWithOtherContent_IsNotShownInFull(string contentType, string imageData)
    {
        ViewOf(new { contentType, imageData }).Refusal.Should().StartWith("This proposal cannot be approved: ");
        ViewOf(new { icon = $"data:{contentType};base64,{imageData}" }).Refusal.Should().StartWith("This proposal cannot be approved: ");
    }

    [UnitTheory]
    [InlineData("image/png", Png)]
    [InlineData("image/jpeg", Jpeg)]
    [InlineData("image/gif", Gif)]
    public void Of_PictureWithExtraBytes_IsNotShownInFull(string contentType, string picture)
    {
        byte[] content = [.. Convert.FromBase64String(picture), .. "extra"u8, .. Convert.FromBase64String(picture)[^12..]];

        ViewOf(new { contentType, imageData = Convert.ToBase64String(content) }).Refusal.Should().StartWith("This proposal cannot be approved: ");
    }

    [UnitTest]
    public void Of_ContentThatIsNotShown_NamesTheFieldAndTheRemedy()
    {
        ViewOf(new { symbol = new { contentType = "image/jpeg", imageData = Png } }).Refusal.Should()
            .Be("This proposal cannot be approved: \"imageData\" cannot be shown in full. Reject it, and propose the change again with the picture saved as PNG, or as JPEG without a thumbnail.");
        ViewOf(new { title = "token=first second" }).Refusal.Should()
            .Be("This proposal cannot be approved: \"title\" cannot be shown in full. Reject it, and propose the change again with each credential in a field of its own.");
    }

    [UnitTest]
    public void Of_PictureInAnotherField_IsNotShownInFull()
        => ViewOf(new { contentType = "image/png", label = Png }).Refusal.Should().StartWith("This proposal cannot be approved: ");

    [UnitTest]
    public void Of_LicenseUpload_NamesTheFileBySizeAndDigest()
    {
        var view = ProposalContentView.Of(ReviewedProposal.With("""{"parameters":{"body":"license file"}}""") with { OperationId = "admin.license.upload" });

        view.ExecutionPayload.Should().Contain("[12 bytes, sha256 ").And.NotContain("license file");
        view.Refusal.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("""{"title":"Sites"}""", new string[0])]
    [InlineData("""{"title":"[REDACTED]"}""", new string[0])]
    [InlineData("""{"password":"a"}""", new[] { "1 credential value is replaced with [REDACTED]." })]
    [InlineData("""{"password":"a","link":"token=b"}""", new[] { "2 credential values are replaced with [REDACTED]." })]
    public void Warnings_NameTheNumberOfReplacedValues(string payload, string[] expected)
    {
        var proposal = ReviewedProposal.With(payload);

        ProposalContentView.Of(proposal).Warnings.Should().Equal(expected);
    }

    [UnitTheory]
    [InlineData(OperationProposalStatus.AwaitingApproval, 1)]
    [InlineData(OperationProposalStatus.Rejected, 0)]
    public void BlockingReasons_OpenProposalNotShownInFull_NamesTheReason(OperationProposalStatus status, int expected)
    {
        var proposal = ReviewedProposal.With("""{"title":"token=a b"}""") with { Status = status };

        ProposalContentView.Of(proposal).BlockingReasons.Should().HaveCount(expected);
    }

    private static string OpaqueText(int bytes)
        => Convert.ToBase64String([.. Enumerable.Range(0, bytes).Select(static index => (byte)(index * 37))]);

    private static ProposalContentView ViewOf(object parameters) => ProposalContentView.Of(ReviewedProposal.With(parameters));

    private static ProposalContentView ViewOfPayload(string payload) => ProposalContentView.Of(ReviewedProposal.With(payload));

    private static string? Property(ProposalContentView view, string name)
        => JsonSerializer.Deserialize<JsonElement>(view.ExecutionPayload!).GetProperty(name).GetString();
}
