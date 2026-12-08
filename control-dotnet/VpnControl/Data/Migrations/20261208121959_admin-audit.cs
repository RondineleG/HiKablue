using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VpnControl.Data.Migrations
{
    /// <inheritdoc />
    public partial class AdminAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "admin_audit",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    correlation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    actor_issuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    actor_subject = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    actor_role = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    operation = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    target_id = table.Column<Guid>(type: "uuid", nullable: true),
                    outcome = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    reason = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    node_id = table.Column<string>(type: "text", nullable: true),
                    backend_id = table.Column<string>(type: "text", nullable: true),
                    snapshot_revision = table.Column<long>(type: "bigint", nullable: true),
                    snapshot_digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_admin_audit", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_admin_audit_correlation_id",
                table: "admin_audit",
                column: "correlation_id");

            migrationBuilder.CreateIndex(
                name: "IX_admin_audit_occurred_at",
                table: "admin_audit",
                column: "occurred_at");
            migrationBuilder.Sql("""
                REVOKE ALL ON public.admin_audit FROM PUBLIC;
                CREATE FUNCTION public.reject_admin_audit_rewrite() RETURNS trigger
                LANGUAGE plpgsql SET search_path = pg_catalog AS $$
                BEGIN
                    RAISE EXCEPTION 'administrative audit is append-only' USING ERRCODE = '42501';
                END;
                $$;
                CREATE TRIGGER admin_audit_append_only
                BEFORE UPDATE OR DELETE OR TRUNCATE ON public.admin_audit
                FOR EACH STATEMENT EXECUTE FUNCTION public.reject_admin_audit_rewrite();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "admin_audit");
            migrationBuilder.Sql("DROP FUNCTION public.reject_admin_audit_rewrite();");
        }
    }
}
