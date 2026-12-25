using NodaTime;

namespace Pulsas.PacketProcessing.Contracts.Analytics;

// Path resolution quality is compared per region and hop-prefix width against the
// same UTC hours on prior days. Missing or pruned hours make the occurrence
// uncertain; they never prove that resolution recovered.
public interface IResolutionDeclineManager
{
    Task CheckAsync(Instant now, CancellationToken cancellationToken);
}
