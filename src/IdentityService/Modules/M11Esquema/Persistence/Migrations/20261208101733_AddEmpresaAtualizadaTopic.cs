using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IdentityService.Modules.M11Esquema.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddEmpresaAtualizadaTopic : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_message_topic",
                table: "outbox_message");

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_message_topic",
                table: "outbox_message",
                sql: "topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida','usuario_cadastrado','empresa_atualizada')");
        }

        /// <inheritdoc />
        /// <remarks>
        /// ATENÇÃO: volta a restrição aos 5 tópicos antigos e FALHA se já existir linha de outbox_message com
        /// topic = 'empresa_atualizada' (a restrição antiga não a aceita). Tratar essas linhas antes de reverter.
        /// </remarks>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_message_topic",
                table: "outbox_message");

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_message_topic",
                table: "outbox_message",
                sql: "topic IN ('empresa_cadastrada','tenant_bloqueado','usuario_bloqueado','sessao_comprometida','usuario_cadastrado')");
        }
    }
}
