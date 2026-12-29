using Microsoft.Extensions.Configuration;

namespace Honua.Core.Configuration;

public static class ConfigurationFeatureExtensions
{
    public static bool IsFeatureEnabled(this IConfiguration configuration, string featureName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(featureName);

        var normalized = featureName.StartsWith("HONUA_", StringComparison.OrdinalIgnoreCase)
            ? featureName["HONUA_".Length..]
            : featureName;

        var candidateKeys = new[]
        {
            $"HONUA_{normalized}",
            normalized,
            $"Features:{normalized}"
        };

        foreach (var rawValue in candidateKeys.Select(key => configuration[key]))
        {
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                continue;
            }

            if (bool.TryParse(rawValue, out var enabled))
            {
                return enabled;
            }

            var token = rawValue.Trim();
            return token.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("on", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("enabled", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
