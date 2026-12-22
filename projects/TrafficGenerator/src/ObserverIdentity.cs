using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Pulsas.TrafficGenerator;

public record ObserverIdentity(
    string PublicKey,
    string Name,
    string? Region = null,
    string Model = "RAK4631",
    string Firmware = "v1.17.0",
    string? ClientVersion = "meshcore-dev/meshcore-ha:3.0.7"
)
{
    // Synthetic devices booted before the generator started. The reference instant is
    // per process and the boot offset is per identity, so MQTT reconnects and replay
    // speed do not reset reported device uptime.
    private static readonly DateTimeOffset SyntheticBootReference = DateTimeOffset.UtcNow;

    // Whole elapsed seconds since the synthetic device boot, clamped at zero.
    public long SyntheticUptimeSeconds(DateTimeOffset at)
    {
        var boot = SyntheticBootReference - TimeSpan.FromSeconds(InitialUptimeSeconds(PublicKey));
        return Math.Max(0, (long)Math.Floor((at - boot).TotalSeconds));
    }

    // Two hours to forty-five days of prior runtime, stable per public key.
    private static long InitialUptimeSeconds(string publicKey)
    {
        const long minimum = 2 * 60 * 60;
        const long maximum = 45 * 24 * 60 * 60;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(publicKey));
        return minimum
            + (long)(BinaryPrimitives.ReadUInt64LittleEndian(digest) % (ulong)(maximum - minimum));
    }
}
