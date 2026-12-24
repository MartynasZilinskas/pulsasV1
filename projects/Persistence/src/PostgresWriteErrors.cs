using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Pulsas.Persistence;

public static class PostgresWriteErrors
{
    public static bool PacketRetired(DbUpdateException exception) =>
        exception.InnerException
            is PostgresException
            {
                SqlState: PostgresErrorCodes.ForeignKeyViolation,
                SchemaName: "public"
            } error
        && (error.TableName, error.ConstraintName)
            is
                ("packets", "FK_packets_packet_contents_ContentId")
                or
                ("packet_receptions", "FK_packet_receptions_packets_PacketId")
                or
                ("path_steps", "FK_path_steps_path_steps_ParentStepId_ContentId")
                or
                ("path_segments", "FK_path_segments_path_steps_PathStepId")
                or
                ("packets", "FK_packets_path_steps_LastPathStepId_ContentId");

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
