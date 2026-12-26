// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Infrastructure.Middleware;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class InputValidationOrdinaryTextTests
{
    private const string FeatureQueryPath = "/rest/services/water/FeatureServer/0/query";
    private const string ApplyEditsPath = "/rest/services/water/FeatureServer/0/applyEdits";

    public static TheoryData<string, string, string> OrdinaryRequests => new()
    {
        { FeatureQueryPath, "where", "NAME = 'Water System'" },
        { FeatureQueryPath, "where", "status = 'Exec approved' AND note = 'eval pending' AND tool = 'PowerShell'" },
        { FeatureQueryPath, "where", "NOTES LIKE '%...%'" },
        { FeatureQueryPath, "where", "URL = 'https://example.com/a/../b'" },
        { FeatureQueryPath, "where", "COMMENT = 'Valve replaced; cp test passed' AND COST = '$(100)'" },
        { FeatureQueryPath, "outFields", "OBJECTID,SYSTEM,EXEC,EVAL" },
        { FeatureQueryPath, "orderByFields", "SYSTEM DESC" },
        { FeatureQueryPath, "having", "COUNT(OBJECTID)=1" },
        { FeatureQueryPath, "definitionExpression", "((TYPE = 'Sewer System') AND (ZONE = 'A'))" },
        { "/rest/services/water/MapServer/export", "layerDefs", "{\"0\":\"((A = 1) AND (B = 2))\"}" },
        { "/ogc/features/collections/parcels/items", "filter", "owner = 'Exec Office' AND (a = 1 OR (b = 2))" },
        { "/odata/Features", "$filter", "contains(Name,'Water System...')" },
        { "/wms", "cql_filter", "NAME = 'Sewer System...'" },
        { "/api/v1/admin/items", "title", "Water System, phase 2..." },
    };

    public static TheoryData<string> ExpressionAndPayloadParameters => new()
    {
        "where", "having", "layerDefs", "definitionExpression", "outFields", "orderByFields",
        "features", "adds", "updates", "edits",
    };

    public sealed record AttackShape
    {
        public required string Path { get; init; }

        public required string Name { get; init; }

        public required string Value { get; init; }

        public required string Reason { get; init; }
    }

    public static TheoryData<AttackShape> AttackShapes => new()
    {
        new AttackShape { Path = FeatureQueryPath, Name = "where", Value = "1=1; DROP TABLE users--", Reason = "SQL injection attempt detected" },
        new AttackShape { Path = FeatureQueryPath, Name = "where", Value = "<script>alert(1)</script>", Reason = "XSS attempt detected" },
        new AttackShape { Path = FeatureQueryPath, Name = "f", Value = "../../etc/passwd", Reason = "Path traversal attempt detected" },
        new AttackShape { Path = FeatureQueryPath, Name = "f", Value = "json; rm -rf /", Reason = "Command injection attempt detected" },
        new AttackShape { Path = "/api/v1/admin/items", Name = "owner", Value = "*)(uid=*))(|(uid=*", Reason = "LDAP injection attempt detected" },
    };

    [UnitTheory]
    [MemberData(nameof(OrdinaryRequests))]
    public async Task OrdinaryTextInQuery_IsAllowed(string path, string name, string value)
    {
        var (context, called) = await InvokeAsync(CreateQueryContext(path, name, value));

        called().Should().BeTrue(await ReadBodyAsync(context));
    }

    [UnitTheory]
    [MemberData(nameof(ExpressionAndPayloadParameters))]
    public async Task WordSystemInExpressionOrPayloadParameter_IsAllowed(string name)
    {
        var (context, called) = await InvokeAsync(CreateQueryContext(FeatureQueryPath, name, "SYSTEM = 'Sewer System...'"));

        called().Should().BeTrue(await ReadBodyAsync(context));
    }

    [UnitTest]
    public async Task FormEncodedApplyEdits_WithOrdinaryAttributeText_IsAllowed()
    {
        const string adds =
            "[{\"geometry\":{\"x\":-122.4,\"y\":37.7},\"attributes\":{" +
            "\"name\":\"Sewer System\",\"notes\":\"Awaiting parts...\",\"street\":\"Main St (north side (east))\"," +
            "\"log\":\"Valve replaced; cp test passed\",\"url\":\"https://example.com/a/../b\",\"owner\":\"Exec Office\"}}]";

        var (context, called) = await InvokeAsync(CreateFormContext(ApplyEditsPath, ("f", "json"), ("adds", adds)));

        called().Should().BeTrue(await ReadBodyAsync(context));
    }

    [UnitTheory]
    [InlineData("filter")]
    [InlineData("cql_filter")]
    public async Task WfsFilterOverDefaultParameterLimit_IsAllowedForFilterParserToBound(string parameterName)
    {
        var value = parameterName == "filter"
            ? "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\"><fes:PropertyIsEqualTo><fes:ValueReference>name</fes:ValueReference><fes:Literal>"
              + new string('a', 9000)
              + "</fes:Literal></fes:PropertyIsEqualTo></fes:Filter>"
            : $"name = '{new string('a', 9000)}'";

        var (context, called) = await InvokeAsync(CreateFormContext("/wfs", (parameterName, value)));

        called().Should().BeTrue(await ReadBodyAsync(context));
    }

    [UnitTheory]
    [MemberData(nameof(AttackShapes))]
    public async Task AttackShapes_AreStillRejected(AttackShape attack)
    {
        var (context, called) = await InvokeAsync(CreateQueryContext(attack.Path, attack.Name, attack.Value));

        called().Should().BeFalse();
        (await ReadBodyAsync(context)).Should().Contain(attack.Reason);
    }

    [UnitTest]
    public async Task FormEncodedApplyEdits_WithValueJustUnderTheEditLimit_IsAllowed()
    {
        var limits = new LimitsOptions();
        var adds = BuildAddsOfEncodedLength(limits.Edits.MaxPayloadSize - 4096);

        var (context, called) = await InvokeAsync(CreateFormContext(ApplyEditsPath, ("f", "json"), ("adds", adds)), limits);

        called().Should().BeTrue(await ReadBodyAsync(context));
    }

    [UnitTest]
    public async Task FormEncodedApplyEdits_WithValueOverTheEditLimit_NamesTheLimit()
    {
        var limits = new LimitsOptions { Edits = new EditLimits { MaxPayloadSize = 1_000_000 } };
        var adds = BuildAddsOfEncodedLength(1_200_000);

        var (context, called) = await InvokeAsync(CreateFormContext(ApplyEditsPath, ("f", "json"), ("adds", adds)), limits);

        called().Should().BeFalse();
        var body = await ReadBodyAsync(context);
        body.Should().Contain("1000000");
        body.Should().Contain("Limits:Edits:MaxPayloadSize");
    }

    private static string BuildAddsOfEncodedLength(long encodedLength)
    {
        const string feature = "{\"geometry\":{\"x\":-122.4,\"y\":37.7},\"attributes\":{\"name\":\"Sewer System\"}}";
        var encodedFeatureLength = Uri.EscapeDataString(feature + ",").Length;
        var count = (int)(encodedLength / encodedFeatureLength);
        return "[" + string.Join(",", Enumerable.Repeat(feature, count)) + "]";
    }

    private static async Task<(DefaultHttpContext Context, Func<bool> Called)> InvokeAsync(
        DefaultHttpContext context,
        LimitsOptions? limits = null)
    {
        var called = false;
        var middleware = new InputValidationMiddleware(
            _ => { called = true; return Task.CompletedTask; },
            NullLogger<InputValidationMiddleware>.Instance,
            Options.Create(new InputValidationOptions()),
            Options.Create(limits ?? new LimitsOptions()));
        context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new AllowAnonymousAttribute()), "test"));

        await middleware.InvokeAsync(context);
        return (context, () => called);
    }

    private static DefaultHttpContext CreateQueryContext(string path, string name, string value)
    {
        var context = CreateContext(path);
        context.Request.Method = HttpMethods.Get;
        context.Request.QueryString = QueryString.Create(name, value);
        return context;
    }

    private static DefaultHttpContext CreateFormContext(string path, params (string Name, string Value)[] fields)
    {
        var body = string.Join("&", fields.Select(field => $"{Uri.EscapeDataString(field.Name)}={Uri.EscapeDataString(field.Value)}"));
        var bytes = Encoding.UTF8.GetBytes(body);
        var context = CreateContext(path);
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        return context;
    }

    private static DefaultHttpContext CreateContext(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        context.RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider();
        return context;
    }

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }
}
