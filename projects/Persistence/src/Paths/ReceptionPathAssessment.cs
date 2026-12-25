using NodaTime;

namespace Pulsas.Persistence.Paths;

// Processing never reassesses history. Only explicit administrative corrections change Result.
public class ReceptionPathAssessment
{
    public Guid ReceptionId { get; init; }
    public Instant AssessedAt { get; init; }
    public required string PolicyVersion { get; init; }
    public bool AdmitsNeighbourEvidence { get; init; }
    public required string Result { get; init; }

    // Projection bookkeeping only. The recorded result and policy are immutable.
    public bool HopsProjected { get; set; }

    // Readiness marker for the summary-only snapshot format. Rows converted by setup
    // set it once; live reads never decode historical evidence for false rows.
    public bool SummaryStored { get; set; }
}
