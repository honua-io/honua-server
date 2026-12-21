// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;

namespace Honua.Architecture.Tests;

[global::Xunit.Trait("Category", "Architecture")]
public sealed class ProgramMiddlewareOrderGuardTests
{
    [ArchitectureTest]
    public void ProgramPipeline_PlacesLimitsBeforeAuthAndInputValidationAfterAuthorization()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var programPath = ArchitectureTestHelpers.CombinePath(repoRoot, "src", "Honua.Server", "Program.cs");
        var source = File.ReadAllText(programPath);

        var limits = source.IndexOf("app.UseLimitsEnforcement();", StringComparison.Ordinal);
        var auth = source.IndexOf("app.UseAuthentication();", StringComparison.Ordinal);
        var clamp = source.IndexOf("app.UseAnonymousImportPayloadClamp();", StringComparison.Ordinal);
        var mcpBearer = source.IndexOf("UseMcpBearerAuthentication(app);", StringComparison.Ordinal);
        var rateLimit = source.LastIndexOf("app.UseRateLimiting();", StringComparison.Ordinal);
        var authorization = source.IndexOf("app.UseAuthorization();", StringComparison.Ordinal);
        var inputValidation = source.IndexOf("app.UseInputValidation();", StringComparison.Ordinal);

        limits.Should().BeGreaterThan(0);
        auth.Should().BeGreaterThan(limits, "request body limits and timeouts must run before authentication");
        clamp.Should().BeGreaterThan(auth, "unauthenticated payload clamping must run after authentication");
        clamp.Should().BeGreaterThan(mcpBearer, "an MCP bearer caller must not be clamped as anonymous");
        rateLimit.Should().BeGreaterThan(clamp);
        authorization.Should().BeGreaterThan(rateLimit);
        inputValidation.Should().BeGreaterThan(
            authorization,
            "input validation parses request bodies and must run after authentication, rate limiting, and authorization");

        source.Should().Contain("MaxConcurrentConnections");
        source.Should().Contain("MinRequestBodyDataRate");
        source.Should().Contain("RequestHeadersTimeout");
    }
}
