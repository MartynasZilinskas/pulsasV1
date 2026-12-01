namespace Pulsas.MeshCore.Payloads.Control;

public record DiscoveryRequest(uint Tag, byte RoleFilter, bool PrefixOnly, uint? Since);
