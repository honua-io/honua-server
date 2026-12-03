// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.RateLimiting.Abstractions;
using Honua.Server.Features.Admin.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.RateLimiting;

public static class RateLimitingMiddlewareExtensions
{
    private static readonly string[] RateLimitingGroups = ["General", "Throttles"];

    public static IServiceCollection AddRateLimiting(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        RejectRemovedSettings(configuration);

        services.Configure<RateLimitingOptions>(
            configuration.GetSection(RateLimitingOptions.SectionName));
        services.Configure<RateLimitThrottleOptions>(
            configuration.GetSection(RateLimitThrottleOptions.SectionName));

        services.TryAddSingleton<IRateLimitPolicyStore, InMemoryRateLimitPolicyStore>();

        services.AddSingleton<IValidateOptions<RateLimitingOptions>>(
            new RateLimitingOptionsValidator());
        services.AddSingleton<IValidateOptions<RateLimitThrottleOptions>>(
            new RateLimitThrottleOptionsValidator());

        return services;
    }

    public static IApplicationBuilder UseRateLimiting(this IApplicationBuilder app)
        => app.UseRateLimitingMiddleware(requestThrottle: null);

    // Meters every request in the branch, typically one already known to carry an invalid credential.
    public static IApplicationBuilder UseInvalidCredentialThrottle(this IApplicationBuilder app)
        => app.UseRateLimitingMiddleware(EndpointThrottle.InvalidCredential);

    internal static void RejectRemovedSettings(IConfiguration configuration)
    {
        var removed = configuration.GetSection(RateLimitingOptions.ParentSectionName).GetChildren()
            .Where(setting => !RateLimitingGroups.Contains(setting.Key, StringComparer.OrdinalIgnoreCase))
            .Select(setting => setting.Path)
            .ToList();
        if (removed.Count > 0)
        {
            throw new InvalidOperationException(
                $"{string.Join(", ", removed)} is no longer read. General request limits are set under " +
                $"{RateLimitingOptions.SectionName} (off by default) and sign-in, token, invalid-credential and AI proxy " +
                $"throttles under {RateLimitThrottleOptions.SectionName} (on by default). Move or remove the setting.");
        }
    }

    private static IApplicationBuilder UseRateLimitingMiddleware(this IApplicationBuilder app, EndpointThrottle? requestThrottle)
    {
        ArgumentNullException.ThrowIfNull(app);

        // Resolve database-backed policies only after guarded startup has completed.
        // Lazy preserves one middleware instance for each pipeline branch.
        return app.Use(next =>
        {
            var middleware = new Lazy<RateLimitingMiddleware>(() =>
            {
                var services = app.ApplicationServices;
                return new RateLimitingMiddleware(
                    next,
                    new RateLimitingDependencies
                    {
                        PolicyStore = services.GetRequiredService<IRateLimitPolicyStore>(),
                        Options = services.GetRequiredService<IOptions<RateLimitingOptions>>(),
                        Throttles = services.GetRequiredService<IOptions<RateLimitThrottleOptions>>(),
                        RequestThrottle = requestThrottle,
                        Logger = services.GetRequiredService<ILogger<RateLimitingMiddleware>>(),
                        TimeProvider = services.GetService<TimeProvider>() ?? TimeProvider.System
                    });
            });
            return context => middleware.Value.InvokeAsync(context);
        });
    }
}

internal sealed class RateLimitingOptionsValidator : IValidateOptions<RateLimitingOptions>
{
    public ValidateOptionsResult Validate(string? name, RateLimitingOptions options)
    {
        var errors = new List<string>();

        if (options.GlobalRequestsPerMinute <= 0)
        {
            errors.Add("GlobalRequestsPerMinute must be greater than 0");
        }

        if (options.GlobalRequestsPerMinute > 100000)
        {
            errors.Add("GlobalRequestsPerMinute must not exceed 100,000 for performance reasons");
        }

        if (options.QueryRequestsPerMinute <= 0)
        {
            errors.Add("QueryRequestsPerMinute must be greater than 0");
        }

        if (options.UploadRequestsPerMinute <= 0)
        {
            errors.Add("UploadRequestsPerMinute must be greater than 0");
        }

        if (options.MetadataRequestsPerMinute <= 0)
        {
            errors.Add("MetadataRequestsPerMinute must be greater than 0");
        }

        return errors.Count > 0 ? ValidateOptionsResult.Fail(errors) : ValidateOptionsResult.Success;
    }
}
