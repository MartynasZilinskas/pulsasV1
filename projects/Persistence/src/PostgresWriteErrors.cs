using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Pulsas.Persistence;

public static class PostgresWriteErrors
{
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
