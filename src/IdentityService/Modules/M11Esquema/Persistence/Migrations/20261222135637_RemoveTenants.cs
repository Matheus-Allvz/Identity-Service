using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IdentityService.Modules.M11Esquema.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RemoveTenants : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_auth_audit_log_group_id",
                table: "auth_audit_log");

            migrationBuilder.DropForeignKey(
                name: "fk_auth_audit_log_tenant_id",
                table: "auth_audit_log");

            migrationBuilder.DropForeignKey(
                name: "fk_refresh_token_active_tenant_id",
                table: "refresh_token");

            migrationBuilder.DropForeignKey(
                name: "fk_refresh_token_group_id",
                table: "refresh_token");

            migrationBuilder.DropTable(
                name: "member_role");

            migrationBuilder.DropTable(
                name: "tenant_scope");

            migrationBuilder.DropTable(
                name: "role");

            migrationBuilder.DropTable(
                name: "tenant_member");

            migrationBuilder.DropTable(
                name: "tenant");

            migrationBuilder.DropTable(
                name: "economic_group");

            migrationBuilder.DropIndex(
                name: "ix_refresh_token_active_tenant_id",
                table: "refresh_token");

            migrationBuilder.DropIndex(
                name: "ix_refresh_token_allowed_tenants",
                table: "refresh_token");

            migrationBuilder.DropIndex(
                name: "ix_refresh_token_group_id",
                table: "refresh_token");

            migrationBuilder.DropCheckConstraint(
                name: "ck_refresh_token_active_scope",
                table: "refresh_token");

            migrationBuilder.DropCheckConstraint(
                name: "ck_refresh_token_context",
                table: "refresh_token");

            migrationBuilder.DropCheckConstraint(
                name: "ck_refresh_token_view_mode",
                table: "refresh_token");

            migrationBuilder.DropIndex(
                name: "ix_auth_audit_log_group_id",
                table: "auth_audit_log");

            migrationBuilder.DropIndex(
                name: "ix_auth_audit_log_tenant_id_created_at",
                table: "auth_audit_log");

            migrationBuilder.DropCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log");

            migrationBuilder.DropCheckConstraint(
                name: "ck_auth_audit_log_ticket_id",
                table: "auth_audit_log");

            migrationBuilder.DropColumn(
                name: "active_scope",
                table: "refresh_token");

            migrationBuilder.DropColumn(
                name: "active_tenant_id",
                table: "refresh_token");

            migrationBuilder.DropColumn(
                name: "allowed_tenants",
                table: "refresh_token");

            migrationBuilder.DropColumn(
                name: "group_id",
                table: "refresh_token");

            migrationBuilder.DropColumn(
                name: "view_mode",
                table: "refresh_token");

            migrationBuilder.DropColumn(
                name: "group_id",
                table: "auth_audit_log");

            migrationBuilder.DropColumn(
                name: "ticket_id",
                table: "auth_audit_log");

            // Remover e criar, não renomear: id de tenant não é id de projeto.
            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "auth_audit_log");

            migrationBuilder.AddColumn<Guid>(
                name: "project_id",
                table: "auth_audit_log",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log",
                sql: "event_type IN ('LOGIN_SUCCESS','LOGIN_FAILED','USER_LOCKED','TOKEN_REFRESHED','TOKEN_REUSE_DETECTED','LOGOUT','USER_STATUS_CHANGED','USER_CREATED','PASSWORD_CHANGED','TEMP_PASSWORD_REISSUED','USER_DELETED','USER_RESTORED','USER_UPDATED','EMAIL_CHANGE_REQUESTED','USER_UNLOCKED','SESSION_REVOKED','SESSIONS_LISTED','INVITE_SENT','INVITE_ACCEPTED','ANONYMIZATION_REQUESTED','USER_ANONYMIZED','DATA_EXPORTED')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log");

            // Remover e criar, não renomear: id de tenant não é id de projeto.
            migrationBuilder.DropColumn(
                name: "project_id",
                table: "auth_audit_log");

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "auth_audit_log",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "active_scope",
                table: "refresh_token",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "active_tenant_id",
                table: "refresh_token",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid[]>(
                name: "allowed_tenants",
                table: "refresh_token",
                type: "uuid[]",
                nullable: false,
                defaultValue: new Guid[0]);

            migrationBuilder.AddColumn<Guid>(
                name: "group_id",
                table: "refresh_token",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "view_mode",
                table: "refresh_token",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "NONE");

            migrationBuilder.AddColumn<Guid>(
                name: "group_id",
                table: "auth_audit_log",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ticket_id",
                table: "auth_audit_log",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "economic_group",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    name = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "ACTIVE"),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_economic_group", x => x.id);
                    table.CheckConstraint("ck_economic_group_name", "char_length(btrim(name)) >= 2");
                    table.CheckConstraint("ck_economic_group_status", "status IN ('ACTIVE','SUSPENDED')");
                });

            migrationBuilder.CreateTable(
                name: "role",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    permissions = table.Column<string[]>(type: "text[]", nullable: false),
                    scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_role", x => x.id);
                    table.CheckConstraint("ck_role_name", "name ~ '^[A-Z0-9_]{3,64}$'");
                    table.CheckConstraint("ck_role_permissions", "cardinality(permissions) >= 1 AND array_to_string(permissions, ',') ~ '^[a-z_]+:[a-z_]+(,[a-z_]+:[a-z_]+)*$' AND char_length(array_to_string(permissions, ',')) - char_length(replace(array_to_string(permissions, ','), ',', '')) = cardinality(permissions) - 1");
                    table.CheckConstraint("ck_role_scope", "scope IN ('BUYER','SUPPLIER','CARRIER','TENANT_ADMIN')");
                });

            migrationBuilder.CreateTable(
                name: "tenant",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    group_id = table.Column<Guid>(type: "uuid", nullable: false),
                    branch_type = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    cnpj = table.Column<string>(type: "char(14)", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    geo_lat = table.Column<decimal>(type: "numeric(9,6)", nullable: false),
                    geo_lng = table.Column<decimal>(type: "numeric(9,6)", nullable: false),
                    legal_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "ACTIVE"),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tenant", x => x.id);
                    table.CheckConstraint("ck_tenant_branch_type", "branch_type IN ('HQ','BRANCH')");
                    table.CheckConstraint("ck_tenant_cnpj", "cnpj ~ '^[0-9]{14}$'");
                    table.CheckConstraint("ck_tenant_geo_lat", "geo_lat BETWEEN -90 AND 90");
                    table.CheckConstraint("ck_tenant_geo_lng", "geo_lng BETWEEN -180 AND 180");
                    table.CheckConstraint("ck_tenant_legal_name", "char_length(btrim(legal_name)) >= 2");
                    table.CheckConstraint("ck_tenant_status", "status IN ('ACTIVE','SUSPENDED')");
                    table.ForeignKey(
                        name: "fk_tenant_group_id",
                        column: x => x.group_id,
                        principalTable: "economic_group",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tenant_member",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    can_view_group = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    is_owner = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false, defaultValue: "ACTIVE"),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tenant_member", x => x.id);
                    table.UniqueConstraint("ak_tenant_member_id_tenant_id", x => new { x.id, x.tenant_id });
                    table.CheckConstraint("ck_tenant_member_status", "status IN ('ACTIVE','SUSPENDED')");
                    table.ForeignKey(
                        name: "fk_tenant_member_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_tenant_member_user_id",
                        column: x => x.user_id,
                        principalTable: "user_account",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tenant_scope",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tenant_scope", x => x.id);
                    table.CheckConstraint("ck_tenant_scope_scope", "scope IN ('BUYER','SUPPLIER','CARRIER','TENANT_ADMIN')");
                    table.ForeignKey(
                        name: "fk_tenant_scope_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "member_role",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    role_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_member_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_member_role", x => x.id);
                    table.ForeignKey(
                        name: "fk_member_role_role_id",
                        column: x => x.role_id,
                        principalTable: "role",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_member_role_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenant",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_member_role_tenant_member",
                        columns: x => new { x.tenant_member_id, x.tenant_id },
                        principalTable: "tenant_member",
                        principalColumns: new[] { "id", "tenant_id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_refresh_token_active_tenant_id",
                table: "refresh_token",
                column: "active_tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_refresh_token_allowed_tenants",
                table: "refresh_token",
                column: "allowed_tenants")
                .Annotation("Npgsql:IndexMethod", "GIN");

            migrationBuilder.CreateIndex(
                name: "ix_refresh_token_group_id",
                table: "refresh_token",
                column: "group_id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_refresh_token_active_scope",
                table: "refresh_token",
                sql: "active_scope IS NULL OR active_scope IN ('BUYER','SUPPLIER','CARRIER','TENANT_ADMIN')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_refresh_token_context",
                table: "refresh_token",
                sql: "(view_mode = 'NONE' AND group_id IS NULL AND active_tenant_id IS NULL AND active_scope IS NULL AND cardinality(allowed_tenants) = 0) OR (view_mode = 'SINGLE' AND group_id IS NOT NULL AND active_tenant_id IS NOT NULL AND active_scope IS NOT NULL AND allowed_tenants = ARRAY[active_tenant_id]) OR (view_mode = 'MACRO_GROUP' AND group_id IS NOT NULL AND active_tenant_id IS NULL AND active_scope IS NOT NULL AND cardinality(allowed_tenants) BETWEEN 1 AND 50)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_refresh_token_view_mode",
                table: "refresh_token",
                sql: "view_mode IN ('NONE','SINGLE','MACRO_GROUP')");

            migrationBuilder.CreateIndex(
                name: "ix_auth_audit_log_group_id",
                table: "auth_audit_log",
                column: "group_id");

            migrationBuilder.CreateIndex(
                name: "ix_auth_audit_log_tenant_id_created_at",
                table: "auth_audit_log",
                columns: new[] { "tenant_id", "created_at" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_auth_audit_log_event_type",
                table: "auth_audit_log",
                sql: "event_type IN ('LOGIN_SUCCESS','LOGIN_FAILED','USER_LOCKED','CONTEXT_SWITCHED','TOKEN_REFRESHED','TOKEN_REUSE_DETECTED','LOGOUT','TENANT_CREATED','MEMBER_ADDED','TENANT_STATUS_CHANGED','USER_STATUS_CHANGED','USER_CREATED','PASSWORD_CHANGED','TEMP_PASSWORD_REISSUED','MEMBER_ROLES_CHANGED','MEMBER_REMOVED','MEMBER_UPDATED','MEMBER_STATUS_CHANGED','USER_DELETED','USER_RESTORED','USER_UPDATED','EMAIL_CHANGE_REQUESTED','USER_UNLOCKED','SESSION_REVOKED','SESSIONS_LISTED','ROLE_CREATED','ROLE_UPDATED','ROLE_DELETED','INVITE_SENT','INVITE_ACCEPTED','ANONYMIZATION_REQUESTED','USER_ANONYMIZED','DATA_EXPORTED','MEMBER_SESSIONS_REVOKED')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_auth_audit_log_ticket_id",
                table: "auth_audit_log",
                sql: "ticket_id IS NULL OR ticket_id ~ '^[A-Z]{2,10}-[0-9]{1,10}$'");

            migrationBuilder.CreateIndex(
                name: "ix_member_role_role_id",
                table: "member_role",
                column: "role_id");

            migrationBuilder.CreateIndex(
                name: "ix_member_role_tenant_id",
                table: "member_role",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_member_role_tenant_member_id_tenant_id",
                table: "member_role",
                columns: new[] { "tenant_member_id", "tenant_id" });

            migrationBuilder.CreateIndex(
                name: "uq_member_role_member_role",
                table: "member_role",
                columns: new[] { "tenant_member_id", "role_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_role_scope",
                table: "role",
                column: "scope");

            migrationBuilder.CreateIndex(
                name: "uq_role_name",
                table: "role",
                column: "name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_tenant_group_id",
                table: "tenant",
                column: "group_id");

            migrationBuilder.CreateIndex(
                name: "uq_tenant_cnpj",
                table: "tenant",
                column: "cnpj",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_tenant_member_user_id",
                table: "tenant_member",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "uq_tenant_member_id_tenant_id",
                table: "tenant_member",
                columns: new[] { "id", "tenant_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "uq_tenant_member_tenant_user",
                table: "tenant_member",
                columns: new[] { "tenant_id", "user_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "uq_tenant_scope_tenant_id_scope",
                table: "tenant_scope",
                columns: new[] { "tenant_id", "scope" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_auth_audit_log_group_id",
                table: "auth_audit_log",
                column: "group_id",
                principalTable: "economic_group",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_auth_audit_log_tenant_id",
                table: "auth_audit_log",
                column: "tenant_id",
                principalTable: "tenant",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_refresh_token_active_tenant_id",
                table: "refresh_token",
                column: "active_tenant_id",
                principalTable: "tenant",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_refresh_token_group_id",
                table: "refresh_token",
                column: "group_id",
                principalTable: "economic_group",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
