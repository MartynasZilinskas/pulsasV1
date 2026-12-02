using Xunit;

namespace Pulsas.Worker.Tests;

[CollectionDefinition(nameof(GeographyDatabaseCollection))]
public class GeographyDatabaseCollection : ICollectionFixture<GeographyDatabase>;
