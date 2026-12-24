namespace Pulsas.Persistence.Paths;

public class ResolvedHop
{
    public Guid ReceptionId { get; init; }
    public short Position { get; init; }
    public Guid NodeId { get; init; }
    public short Width { get; init; }
}
