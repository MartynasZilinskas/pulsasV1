namespace Pulsas.MeshCore.Payloads.Control;

public union ControlDiscovery(DiscoveryRequest, DiscoveryResponse)
{
    public uint Tag =>
        this switch
        {
            DiscoveryRequest request => request.Tag,
            DiscoveryResponse response => response.Tag,
            null => throw new InvalidOperationException("Uninitialized CONTROL discovery."),
        };
}
