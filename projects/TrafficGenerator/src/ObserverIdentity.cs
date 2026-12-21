namespace Pulsas.TrafficGenerator;

public record ObserverIdentity(
    string PublicKey,
    string Name,
    string? Region = null,
    string Model = "synthetic",
    string Firmware = "pulsas-generator-1"
);
