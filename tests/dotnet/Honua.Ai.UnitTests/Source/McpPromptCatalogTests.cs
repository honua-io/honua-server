// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Core.Features.Operations.Services;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp.Prompts;
using Honua.Ai.Protocols.Mcp.Views;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpPromptCatalogTests
{
    private static readonly string[] CuratedPromptNames =
    {
        "site_selection_analysis",
        "hazard_assessment",
        "permit_review",
        "dashboard_scaffolding",
        "setup_and_publish",
    };

    [UnitTest]
    public void List_AdvertisesTheCuratedRoster()
    {
        var result = McpPromptCatalog.List();

        result.Prompts.Select(p => p.Name)
            .Should().BeEquivalentTo(CuratedPromptNames);
    }

    [UnitTest]
    public void List_IsOrderedByNameForADeterministicSurface()
    {
        var names = McpPromptCatalog.List().Prompts.Select(p => p.Name).ToArray();

        names.Should().BeInAscendingOrder(StringComparer.Ordinal);
    }

    [UnitTest]
    public void List_EveryPrompt_HasTitleDescriptionAndArguments()
    {
        var prompts = McpPromptCatalog.List().Prompts;

        foreach (var prompt in prompts)
        {
            prompt.Title.Should().NotBeNullOrWhiteSpace($"'{prompt.Name}' must carry a display title");
            prompt.Description.Should().NotBeNullOrWhiteSpace($"'{prompt.Name}' must carry a description");
            prompt.Arguments.Should().NotBeEmpty($"'{prompt.Name}' must declare at least one argument");
            prompt.Arguments.Should().OnlyContain(a => !string.IsNullOrWhiteSpace(a.Name));
            prompt.Arguments.Should().OnlyContain(a => !string.IsNullOrWhiteSpace(a.Description));
        }
    }

    [UnitTest]
    public void Get_RendersAUserMessageWithSubstitutedArguments()
    {
        var result = McpPromptCatalog.Get("site_selection_analysis", new Dictionary<string, string>
        {
            ["objective"] = "a new fire station",
            ["studyArea"] = "Travis County",
            ["criteria"] = "near arterial roads",
        });

        result.Messages.Should().ContainSingle();
        var message = result.Messages[0];
        message.Role.Should().Be("user");
        message.Content.Type.Should().Be("text");
        message.Content.Text.Should().Contain("a new fire station");
        message.Content.Text.Should().Contain("Travis County");
        message.Content.Text.Should().Contain("near arterial roads");
        // The template must not leak unresolved placeholders.
        message.Content.Text.Should().NotContain("{objective}");
        message.Content.Text.Should().NotContain("{studyArea}");
        message.Content.Text.Should().NotContain("{criteria}");
    }

    [UnitTest]
    public void Get_ArgumentValueContainingAnotherPlaceholder_StaysLiteral()
    {
        var result = McpPromptCatalog.Get("site_selection_analysis", new Dictionary<string, string>
        {
            ["objective"] = "LITERAL_{criteria}_END",
            ["studyArea"] = "AREA_{objective}_END",
            ["criteria"] = "near arterial roads",
        });

        var text = result.Messages[0].Content.Text;
        text.Should().Contain("LITERAL_{criteria}_END");
        text.Should().Contain("AREA_{objective}_END");
        text.Should().Contain("near arterial roads");
        text.Should().NotContain("LITERAL_near arterial roads_END");
        text.Should().NotContain("AREA_LITERAL_");
    }

    [UnitTest]
    public void Get_OmittedOptionalArgument_RendersANeutralPlaceholderNotTheRawToken()
    {
        // criteria is optional on site_selection_analysis.
        var result = McpPromptCatalog.Get("site_selection_analysis", new Dictionary<string, string>
        {
            ["objective"] = "an EV charging hub",
            ["studyArea"] = "downtown",
        });

        var text = result.Messages[0].Content.Text;
        text.Should().NotContain("{criteria}");
        text.Should().Contain("(not specified)");
    }

    [UnitTest]
    public void Get_MissingRequiredArgument_ThrowsValidation()
    {
        var act = () => McpPromptCatalog.Get("hazard_assessment", new Dictionary<string, string>
        {
            // exposureLayer is required and omitted.
            ["hazard"] = "100-year flood",
        });

        act.Should().Throw<GeoprocessingValidationException>()
            .WithMessage("*exposureLayer*");
    }

    [UnitTest]
    public void Get_BlankRequiredArgument_ThrowsValidation()
    {
        var act = () => McpPromptCatalog.Get("permit_review", new Dictionary<string, string>
        {
            ["parcel"] = "   ",
            ["permitType"] = "ADU",
        });

        act.Should().Throw<GeoprocessingValidationException>()
            .WithMessage("*parcel*");
    }

    [UnitTest]
    public void Get_UnknownPromptName_ThrowsValidation()
    {
        var act = () => McpPromptCatalog.Get("does_not_exist", null);

        act.Should().Throw<GeoprocessingValidationException>()
            .WithMessage("*does_not_exist*");
    }

    [UnitTest]
    public void Prompts_NameOnlyToolsOnTheViewTheySelect_AndDoNotAskForASecondOperator()
    {
        var cases = new (string Prompt, string View, string? ConfigureOnly, Dictionary<string, string> Arguments)[]
        {
            ("setup_and_publish", McpWorkflowViewCatalog.ConfigureViewName, null, new() { ["source"] = "parcels.geojson" }),
            ("dashboard_scaffolding", McpWorkflowViewCatalog.SetupViewName, null, new() { ["topic"] = "outages" }),
            ("site_selection_analysis", McpWorkflowViewCatalog.AnalyzeViewName, null, new()
            {
                ["objective"] = "a fire station",
                ["studyArea"] = "downtown",
            }),
            ("hazard_assessment", McpWorkflowViewCatalog.AnalyzeViewName, null, new()
            {
                ["hazard"] = "flood",
                ["exposureLayer"] = "parcels",
            }),
            ("permit_review", McpWorkflowViewCatalog.AnalyzeViewName, "honua_publish_result", new()
            {
                ["parcel"] = "100",
                ["permitType"] = "ADU",
            }),
        };

        foreach (var (prompt, view, configureOnly, arguments) in cases)
        {
            var text = McpPromptCatalog.Get(prompt, arguments).Messages[0].Content.Text ?? string.Empty;
            text.Should().Contain($"view \"{view}\"", $"'{prompt}' must tell the client which view to select");
            text.Should().NotContain("second operator").And.NotContain("second person")
                .And.NotContain("another operator").And.NotContain("separate operator")
                .And.NotContain("hand that step");

            var named = Regex.Matches(text, "honua_[a-z0-9_]+")
                .Select(match => match.Value)
                .Distinct(StringComparer.Ordinal);
            foreach (var name in named)
            {
                if (configureOnly is not null && string.Equals(name, configureOnly, StringComparison.Ordinal))
                {
                    McpWorkflowViewCatalog.Configure.FindStageIndex(name).Should().BeGreaterThanOrEqualTo(0,
                        $"'{prompt}' may name '{name}' only because it switches to configure");
                    text.Should().Contain("view \"configure\"");
                    continue;
                }

                McpWorkflowViewCatalog.Find(view)!.FindStageIndex(name).Should().BeGreaterThanOrEqualTo(0,
                    $"'{prompt}' names '{name}', which must be a member of view '{view}'");
            }

            if (string.Equals(view, McpWorkflowViewCatalog.AnalyzeViewName, StringComparison.Ordinal))
            {
                text.Should().Contain("analytics.buffer-aggregate").And.Contain("layerId");
                text.Should().Contain("geometry.buffer").And.Contain("WKB");
                text.Should().Contain("honua://catalog/processes");
            }
        }

        var setup = McpPromptCatalog.Get("setup_and_publish", new Dictionary<string, string>
        {
            ["source"] = "parcels.geojson",
        }).Messages[0].Content.Text ?? string.Empty;
        foreach (var exclusion in AdminMcpOperationExclusions.All)
        {
            setup.Should().NotContain(exclusion.ToolName, "audited exclusions are never named by the prompt");
        }

        setup.Should().NotContain("{source}");
        setup.Should().Contain("view \"configure\"");
    }

    [UnitTheory]
    [InlineData("site_selection_analysis")]
    [InlineData("hazard_assessment")]
    [InlineData("permit_review")]
    [InlineData("setup_and_publish")]
    public void Get_ChangingPrompts_SendTheAgentToConsoleApprovalsInsteadOfPromisingToFinishAlone(string prompt)
    {
        var text = McpPromptCatalog.Get(prompt, new Dictionary<string, string>
        {
            ["objective"] = "a fire station",
            ["studyArea"] = "downtown",
            ["hazard"] = "flood",
            ["exposureLayer"] = "parcels",
            ["parcel"] = "100",
            ["permitType"] = "ADU",
            ["source"] = "parcels.geojson",
        }).Messages[0].Content.Text ?? string.Empty;

        text.Should().Contain("Console Approvals").And.Contain("proposalId");
        text.Should().NotContain("finish configuration").And.NotContain("Do not hand that call")
            .And.NotContain("Console and browser Studio are not required");
    }

    [UnitTest]
    public void Get_PermitReview_PublishesTheJobResultByItsJobId()
    {
        var text = McpPromptCatalog.Get("permit_review", new Dictionary<string, string>
        {
            ["parcel"] = "100",
            ["permitType"] = "ADU",
        }).Messages[0].Content.Text ?? string.Empty;

        text.Should().Contain("honua_publish_result, with sourceId set to the completed overlay job's id");
        text.Should().NotContain("honua_publish_service", "that tool publishes a database table the review never has");
    }

    [UnitTest]
    public void Get_SetupAndPublish_OffersResultPublishingForACompletedJob()
    {
        var text = McpPromptCatalog.Get("setup_and_publish", new Dictionary<string, string>
        {
            ["source"] = "parcels.geojson",
        }).Messages[0].Content.Text ?? string.Empty;

        text.Should().Contain("for a completed job, call honua_publish_result with sourceId set to the job id");
        text.Should().NotContain("only for an already materialized table");
    }

    [UnitTest]
    public void Get_SetupAndPublish_SendsTheAgentToTheConsoleWhenSecretReferencesAreNotConfigured()
    {
        var text = McpPromptCatalog.Get("setup_and_publish", new Dictionary<string, string>
        {
            ["source"] = "parcels.geojson",
        }).Messages[0].Content.Text ?? string.Empty;

        text.Should().Contain("ConnectionSecretPrefix").And.Contain("register the connection in the Console");
    }

    [UnitTest]
    public void Get_DescriptorArguments_MatchTheRequiredArgumentsEnforcedAtRender()
    {
        // Every argument flagged required in prompts/list must actually be
        // enforced by prompts/get, so a schema-driven client that supplies all
        // required arguments never hits a validation error.
        foreach (var descriptor in McpPromptCatalog.List().Prompts)
        {
            var allRequired = descriptor.Arguments
                .Where(a => a.Required)
                .ToDictionary(a => a.Name, _ => "value", StringComparer.Ordinal);

            var get = () => McpPromptCatalog.Get(descriptor.Name, allRequired);
            get.Should().NotThrow($"'{descriptor.Name}' renders once every required argument is supplied");

            foreach (var required in descriptor.Arguments.Where(a => a.Required))
            {
                var missing = allRequired
                    .Where(kvp => !string.Equals(kvp.Key, required.Name, StringComparison.Ordinal))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal);

                var act = () => McpPromptCatalog.Get(descriptor.Name, missing);
                act.Should().Throw<GeoprocessingValidationException>(
                    $"'{descriptor.Name}' must require '{required.Name}'");
            }
        }
    }
}
