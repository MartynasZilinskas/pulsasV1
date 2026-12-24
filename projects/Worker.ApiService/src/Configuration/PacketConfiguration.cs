using System.Collections.Immutable;
using Pulsas.PacketProcessing.Core.Chat;

namespace Pulsas.Worker.ApiService.Configuration;

// Immutable startup snapshot for channel reconciliation and content processing.
public class PacketConfiguration
{
    private PacketConfiguration(
        ImmutableArray<ConfiguredChannel> channels,
        string? explicitKeyRevision,
        ImmutableArray<ConfiguredTransportScope> scopes,
        ImmutableDictionary<string, ConfiguredRegion> regions,
        ImmutableDictionary<string, ConfiguredRegionGroup> regionGroups,
        ConfiguredDefaultView? defaultView
    )
    {
        Channels = channels;
        ExplicitKeyRevision = explicitKeyRevision;
        Scopes = scopes;
        Regions = regions;
        RegionGroups = regionGroups;
        DefaultView = defaultView;
    }

    public ImmutableArray<ConfiguredChannel> Channels { get; }
    public string? ExplicitKeyRevision { get; }
    public ImmutableArray<ConfiguredTransportScope> Scopes { get; }
    public ImmutableDictionary<string, ConfiguredRegion> Regions { get; }
    public ImmutableDictionary<string, ConfiguredRegionGroup> RegionGroups { get; }
    public ConfiguredDefaultView? DefaultView { get; }

    public static PacketConfiguration Read(
        IConfigurationRoot configuration,
        bool isDevelopment = false
    )
    {
        using var snapshot = ConfigurationSnapshot.Read(configuration);
        var lithuaniaChat = isDevelopment && snapshot.GetValue<bool>("AspireFixture:LithuaniaChat");
        // Even an empty or null chat declaration overrides the development defaults.
        var hasChat = snapshot
            .GetChildren()
            .Any(c => c.Key.Equals("chat", StringComparison.OrdinalIgnoreCase));
        using var defaults =
            lithuaniaChat && !hasChat
                ? (ConfigurationRoot)
                    new ConfigurationBuilder()
                        .AddJsonFile(
                            Path.Combine(AppContext.BaseDirectory, "configuration", "chat.json")
                        )
                        .Build()
                : null;
        var regions = GeographyConfiguration.ReadRegions(snapshot);
        var groups = GeographyConfiguration.ReadGroups(snapshot, regions);
        return new(
            ChatConfiguration.Read(
                defaults ?? snapshot,
                FixtureName("PublicHashtag"),
                includeSimulationLab: defaults is not null
            ),
            ChatConfiguration.ReadExplicitKeyRevision(snapshot),
            ScopeConfiguration.Read(snapshot, FixtureName("PublicScope"), lithuaniaChat),
            regions,
            groups,
            GeographyConfiguration.ReadDefault(snapshot, regions, groups)
        );

        string? FixtureName(string field)
        {
            var section = snapshot.GetSection("AspireFixture:" + field);
            return isDevelopment && section.Exists()
                ? ConfigurationValues.PublicName(ConfigurationValues.Text(section))
                : null;
        }
    }
}
