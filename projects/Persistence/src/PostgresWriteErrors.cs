using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Pulsas.Persistence;

public static class PostgresWriteErrors
{
    public static bool MeasurementConflict(DbUpdateException exception) =>
        PublicUniqueViolation(exception)
            is ("device_measurements", "ux_device_measurements_sample");

    public static bool NodeKeyConflict(DbUpdateException exception) =>
        PublicUniqueViolation(exception) is ("node_information", "IX_node_information_PublicKey");

    public static bool GroupAliasConflict(DbUpdateException exception) =>
        PublicUniqueViolation(exception) is ("packet_contents", "ux_packet_contents_display_alias");

    public static (string Table, string Constraint)? PublicUniqueViolation(
        DbUpdateException exception
    ) => PublicUniqueViolation(exception.InnerException);

    public static (string Table, string Constraint)? PublicUniqueViolation(Exception? exception) =>
        exception
            is PostgresException
            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                SchemaName: "public",
                TableName: { } table,
                ConstraintName: { } constraint,
            }
            ? (table, constraint)
            : null;
}
