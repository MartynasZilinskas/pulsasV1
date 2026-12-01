using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulsas.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LinkChatMessagesToSinglePayloads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_chat_messages_ChannelId_PayloadHash",
                table: "chat_messages"
            );

            migrationBuilder.DropCheckConstraint(
                name: "ck_message_payload_hash",
                table: "chat_messages"
            );

            migrationBuilder.DropColumn(name: "PayloadHash", table: "chat_messages");

            // Keep the original ID on the payload that supplied the old message's first packet.
            // Split the other links even if their payload no longer has a retained reception.
            migrationBuilder.Sql(
                """
                WITH shared_messages AS (
                    SELECT "ChatMessageId"
                    FROM packet_contents
                    WHERE "ChatMessageId" IS NOT NULL
                    GROUP BY "ChatMessageId"
                    HAVING count(*) > 1
                ), ranked_payloads AS (
                    SELECT c."Id" AS content_id, c."ChatMessageId" AS message_id,
                        row_number() OVER (
                            PARTITION BY c."ChatMessageId"
                            ORDER BY first_rx."ArrivedAt" NULLS LAST,
                                first_rx."PacketId", first_rx."Id", c."Id"
                        ) AS position
                    FROM shared_messages m
                    JOIN packet_contents c ON c."ChatMessageId" = m."ChatMessageId"
                    LEFT JOIN LATERAL (
                        SELECT r."ArrivedAt", r."PacketId", r."Id"
                        FROM packets p
                        JOIN packet_receptions r ON r."PacketId" = p."Id"
                        WHERE p."ContentId" = c."Id"
                        ORDER BY r."ArrivedAt", r."PacketId", r."Id"
                        LIMIT 1
                    ) first_rx ON true
                ), split AS MATERIALIZED (
                    SELECT content_id, message_id, gen_random_uuid() AS new_id
                    FROM ranked_payloads
                    WHERE position > 1
                ), copied AS (
                    INSERT INTO chat_messages ("Id", "ChannelId", "ClaimedSenderName", "Text", "SentAt")
                    SELECT s.new_id, m."ChannelId", m."ClaimedSenderName", m."Text", m."SentAt"
                    FROM split s JOIN chat_messages m ON m."Id" = s.message_id
                    RETURNING "Id"
                )
                UPDATE packet_contents c SET "ChatMessageId" = copied."Id"
                FROM split s JOIN copied ON copied."Id" = s.new_id
                WHERE c."Id" = s.content_id;
                """
            );

            migrationBuilder.DropIndex(
                name: "IX_packet_contents_ChatMessageId",
                table: "packet_contents"
            );

            migrationBuilder.CreateIndex(
                name: "IX_packet_contents_ChatMessageId",
                table: "packet_contents",
                column: "ChatMessageId",
                unique: true
            );

            migrationBuilder.CreateIndex(
                name: "IX_chat_messages_ChannelId",
                table: "chat_messages",
                column: "ChannelId"
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("Reverting would merge distinct encoded messages.");
    }
}
