using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Pulsas.PacketProcessing.Core.Geography;

namespace Pulsas.Worker.ApiService.Configuration;

public static class ScopeConfiguration
{
    public static ImmutableArray<ConfiguredTransportScope> Read(
        IConfiguration configuration,
        string? fixtureScope = null,
        bool lithuaniaChat = false
    )
    {
        var result = ImmutableArray.CreateBuilder<ConfiguredTransportScope>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in ConfigurationValues.List(configuration.GetSection("scopes")))
        {
            ConfigurationValues.Members(section, "name", "key");
            var name = ConfigurationValues.Text(section.GetSection("name"));
            var privateScope = name.StartsWith('$');
            if (
                privateScope
                && (name.Length == 1 || name[1] == '$' || string.IsNullOrWhiteSpace(name[1..]))
            )
            {
                throw new InvalidOperationException(
                    "A private scope requires a name and one leading $."
                );
            }
            name = privateScope ? name : ConfigurationValues.PublicName(name);
            if (!names.Add(name))
            {
                throw new InvalidOperationException("Duplicate transport scope name.");
            }
            if (
                !privateScope
                && section
                    .GetChildren()
                    .Any(child => child.Key.Equals("key", StringComparison.OrdinalIgnoreCase))
            )
            {
                throw new InvalidOperationException(
                    "Only private transport scopes accept a configured Key."
                );
            }
            Add(
                name,
                privateScope
                    ? ConfigurationKeys.Read(section, allow32Bytes: false)
                    : PublicKey(name)
            );
        }
        if (fixtureScope is not null && names.Add(fixtureScope))
        {
            Add(fixtureScope, PublicKey(fixtureScope));
        }
        // International and synthetic lab scopes have no Lithuanian geography outline.
        if (lithuaniaChat)
        {
            foreach (var name in new[] { "#eu", "#lab" })
            {
                if (names.Add(name))
                {
                    Add(name, PublicKey(name));
                }
            }
        }
        if (configuration["GeographyCatalogue"] is { } path)
        {
            foreach (var scope in BoundaryCatalogue.PublicScopes(path))
            {
                var name = ConfigurationValues.PublicName(scope);
                if (names.Add(name))
                {
                    Add(name, PublicKey(name));
                }
            }
        }
        return result.ToImmutable();

        void Add(string name, byte[] key)
        {
            try
            {
                result.Add(new(name, key));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
    }

    private static byte[] PublicKey(string name) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(name))[..16];
}
