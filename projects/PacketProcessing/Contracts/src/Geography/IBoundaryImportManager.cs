using Funcky.Monads;

namespace Pulsas.PacketProcessing.Contracts.Geography;

public interface IBoundaryImportManager
{
    record Import(string CataloguePath);

    record ImportError(string Message);

    record Imported(int ChangedTerritories);

    Task<Either<ImportError, Imported>> ApplyAsync(
        Import import,
        CancellationToken cancellationToken
    );
}
