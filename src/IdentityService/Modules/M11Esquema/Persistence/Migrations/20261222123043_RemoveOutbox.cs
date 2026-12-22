using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IdentityService.Modules.M11Esquema.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RemoveOutbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "outbox_message");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "outbox_message",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    headers = table.Column<string>(type: "jsonb", nullable: false),
                    partition_key = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                    payload = table.Column<string>(type: "jsonb", nullable: false),
                    processed_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    retry_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "PENDING"),
                    topic = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_outbox_message", x => x.id);
                    table.CheckConstraint("ck_outbox_message_failed_retry", "(status = 'FAILED') = (retry_count = 5)");
                    table.CheckConstraint("ck_outbox_message_headers", "jsonb_typeof(headers) = 'object'");
                    table.CheckConstraint("ck_outbox_message_partition_key", "partition_key ~ '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'");
                    table.CheckConstraint("ck_outbox_message_payload", "jsonb_typeof(payload) = 'object'");
                    table.CheckConstraint("ck_outbox_message_processed_at", "(status = 'PENDING') = (processed_at IS NULL)");
                    table.CheckConstraint("ck_outbox_message_retry_count", "retry_count BETWEEN 0 AND 5");
                    table.CheckConstraint("ck_outbox_message_status", "status IN ('PENDING','PUBLISHED','FAILED')");
                    table.CheckConstraint("ck_outbox_message_topic", "topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida','usuario_cadastrado','empresa_atualizada','usuario_atualizado')");
                });

            migrationBuilder.CreateIndex(
                name: "ix_outbox_message_pending",
                table: "outbox_message",
                column: "created_at",
                filter: "status = 'PENDING'");
        }
    }
}
