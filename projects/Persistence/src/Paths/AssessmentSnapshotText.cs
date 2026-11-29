using Microsoft.EntityFrameworkCore;

namespace Pulsas.Persistence.Paths;

public static class AssessmentSnapshotText
{
    [DbFunction("text", IsBuiltIn = true)]
    public static string FromJsonb(string jsonb) =>
        throw new NotSupportedException("Snapshot text is evaluated by PostgreSQL.");

    [DbFunction("octet_length", IsBuiltIn = true)]
    public static int ByteLength(string text) =>
        throw new NotSupportedException("Snapshot byte length is evaluated by PostgreSQL.");
}
