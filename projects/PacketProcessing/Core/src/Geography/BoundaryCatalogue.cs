using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO.Converters;

namespace Pulsas.PacketProcessing.Core.Geography;

public class BoundaryCatalogue
{
    private record Configuration(
        string[] Files,
        Dictionary<string, Territory> Territories,
        Dictionary<string, Scope> Scopes
    );

    private record Territory(
        string Name,
        string Country,
        string? GeoJsonAreaId,
        [property: JsonPropertyName("border_file")] string? BorderFile = null
    );

    private record Scope(string GeoJsonAreaId);

    private record Area(string? Parent, MultiPolygon Shape);

    internal record Region(string Code, string Name, string Country, MultiPolygon? Shape);

    private static readonly JsonSerializerOptions Settings = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private static readonly JsonSerializerOptions GeometrySettings = new()
    {
        Converters =
        {
            new GeoJsonConverterFactory(new GeometryFactory(new PrecisionModel(), 4326)),
        },
    };

    public ReadOnlyMemory<byte> GeoJson { get; }
    internal ImmutableArray<Region> Regions { get; }

    private BoundaryCatalogue(ImmutableArray<Region> regions, byte[] geoJson)
    {
        Regions = regions;
        GeoJson = geoJson;
    }

    private static Configuration ReadConfiguration(string path) =>
        JsonSerializer.Deserialize<Configuration>(File.ReadAllBytes(path), Settings)
        ?? throw new InvalidDataException($"Empty catalogue: {path}");

    public static IEnumerable<string> PublicScopes(string path) =>
        ReadConfiguration(path).Scopes.Keys;

    public static BoundaryCatalogue Load(string path)
    {
        var config = ReadConfiguration(path);
        var root = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var areas = new Dictionary<string, Area>(StringComparer.Ordinal);
        var features = new List<JsonElement>();
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in config.Files)
        {
            AddFile(file, "files");
        }
        foreach (var (code, territory) in config.Territories)
        {
            ValidateText(code, "territory code");
            if (
                territory is null
                || territory.Country.Length != 2
                || !territory.Country.All(char.IsAsciiLetterUpper)
            )
            {
                throw new InvalidDataException($"Invalid territory or country for {code}.");
            }

            ValidateText(territory.Name, code);
            if (territory.BorderFile is { } file)
            {
                AddFile(file, code);
            }
        }
        foreach (var (id, area) in areas)
        {
            var parent = area.Parent;
            var seen = new HashSet<string> { id };
            while (parent is not null)
            {
                if (!seen.Add(parent) || !areas.TryGetValue(parent, out var ancestor))
                {
                    throw new InvalidDataException($"Invalid parent {parent} for area {id}.");
                }

                parent = ancestor.Parent;
            }
        }
        var regions = ImmutableArray.CreateBuilder<Region>();
        var territories = new Dictionary<string, string>();
        foreach (var (code, territory) in config.Territories)
        {
            MultiPolygon? shape = null;
            if (territory.GeoJsonAreaId is { } id)
            {
                if (!areas.TryGetValue(id, out var area))
                {
                    throw new InvalidDataException(
                        $"Territory {code} references missing area {id}."
                    );
                }

                shape = area.Shape;
                foreach (var other in regions)
                {
                    if (other.Shape is not null && shape.Relate(other.Shape, "T********"))
                    {
                        throw new InvalidDataException(
                            $"Territories {code} and {other.Code} overlap."
                        );
                    }
                }
                territories.Add(code, id);
            }
            regions.Add(new(code, territory.Name, territory.Country, shape));
        }
        var scopes = new Dictionary<string, string>();
        foreach (var (name, scope) in config.Scopes)
        {
            ValidateText(name, "scope");
            if (!name.StartsWith('#') || name.Length == 1 || name[1] == '#' || name == "#*")
            {
                throw new InvalidDataException($"Expected a public scope: {name}.");
            }
            if (scope is null || !areas.ContainsKey(scope.GeoJsonAreaId))
            {
                throw new InvalidDataException($"Scope {name} references an unknown area.");
            }

            scopes.Add(name, scope.GeoJsonAreaId);
        }
        var metadata = config.Territories.ToDictionary(
            pair => pair.Key,
            pair => new { name = pair.Value.Name, country = pair.Value.Country }
        );
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                type = "FeatureCollection",
                features,
                associations = new { territories, scopes },
                metadata,
            }
        );
        return new(regions.ToImmutable(), bytes);

        void AddFile(string file, string owner)
        {
            ValidateText(file, owner);
            var fullPath = Path.GetFullPath(file, root);
            if (!files.Add(fullPath))
            {
                return;
            }

            try
            {
                var collection = JsonSerializer.Deserialize<JsonElement>(
                    File.ReadAllBytes(fullPath),
                    Settings
                );
                if (
                    collection.GetProperty("type").GetString() != "FeatureCollection"
                    || collection.TryGetProperty("crs", out _)
                )
                {
                    throw new InvalidDataException(
                        "Expected a WGS84 FeatureCollection without a CRS override."
                    );
                }

                foreach (var feature in collection.GetProperty("features").EnumerateArray())
                {
                    var id = feature.GetProperty("id").GetString();
                    ValidateText(id, "area ID");
                    owner = $"area {id}";
                    if (!areas.TryAdd(id, ReadArea(feature, id)))
                    {
                        throw new InvalidDataException($"Duplicate area {id}.");
                    }

                    features.Add(feature);
                }
            }
            catch (Exception ex)
                when (ex
                        is IOException
                            or InvalidDataException
                            or JsonException
                            or InvalidOperationException
                            or KeyNotFoundException
                            or ArgumentException
                )
            {
                throw new InvalidDataException($"{owner}: cannot load {file}: {ex.Message}", ex);
            }
        }
    }

    private static Area ReadArea(JsonElement feature, string id)
    {
        var properties = feature.GetProperty("properties");
        ValidateText(properties.GetProperty("name").GetString(), id);
        ValidateText(properties.GetProperty("level").GetString(), id);
        var parent = properties.GetProperty("parent").GetString();
        var geometry = feature.GetProperty("geometry");
        if (
            feature.GetProperty("type").GetString() != "Feature"
            || geometry.GetProperty("type").GetString() is not ("Polygon" or "MultiPolygon")
        )
        {
            throw new InvalidDataException($"Expected a polygon feature for {id}.");
        }

        var coordinates = geometry.GetProperty("coordinates");
        if (geometry.GetProperty("type").GetString() == "Polygon")
        {
            ValidateRings(coordinates);
        }
        else
        {
            foreach (var polygon in coordinates.EnumerateArray())
            {
                ValidateRings(polygon);
            }
        }
        MultiPolygon shape = geometry.Deserialize<Geometry>(GeometrySettings) switch
        {
            Polygon polygon => polygon.Factory.CreateMultiPolygon([polygon]),
            MultiPolygon multi => multi,
            _ => throw new InvalidDataException($"Invalid geometry for area {id}."),
        };
        if (shape.IsEmpty || !shape.IsValid)
        {
            throw new InvalidDataException($"Invalid WGS84 boundary for area {id}.");
        }

        shape.Normalize();
        return new(parent, shape);
    }

    private static void ValidateRings(JsonElement polygon)
    {
        if (polygon.GetArrayLength() == 0)
        {
            throw new InvalidDataException("Empty polygon.");
        }
        foreach (var ring in polygon.EnumerateArray())
        {
            var count = ring.GetArrayLength();
            if (count < 4 || !JsonElement.DeepEquals(ring[0], ring[count - 1]))
            {
                throw new InvalidDataException("Expected a closed polygon ring.");
            }
            foreach (var point in ring.EnumerateArray())
            {
                if (
                    point.GetArrayLength() != 2
                    || point[0].GetDouble() is not (>= -180 and <= 180)
                    || point[1].GetDouble() is not (>= -90 and <= 90)
                )
                {
                    throw new InvalidDataException("Expected [longitude, latitude] in WGS84.");
                }
            }
        }
    }

    private static void ValidateText([NotNull] string? value, string owner)
    {
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Any(char.IsControl))
        {
            throw new InvalidDataException($"Invalid text for {owner}.");
        }
    }
}
