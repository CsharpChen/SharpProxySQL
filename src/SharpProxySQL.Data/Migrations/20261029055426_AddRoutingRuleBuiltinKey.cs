using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SharpProxySQL.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRoutingRuleBuiltinKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BuiltinKey",
                table: "RoutingRules",
                type: "TEXT",
                nullable: true);

            // Builtin rules are now defined in code. Keep only legacy rows that carried a
            // project-level opt-out; materialized enabled copies are redundant.
            migrationBuilder.Sql("""
                UPDATE "RoutingRules" SET "BuiltinKey" = CASE
                    WHEN "MatchType" = 'prefix' AND "Pattern" = 'SELECT' THEN 'select'
                    WHEN "MatchType" = 'prefix' AND "Pattern" = 'SHOW' THEN 'show'
                    WHEN "MatchType" = 'prefix' AND "Pattern" = 'EXPLAIN' THEN 'explain'
                    WHEN "MatchType" = 'prefix' AND "Pattern" = 'INSERT' THEN 'insert'
                    WHEN "MatchType" = 'prefix' AND "Pattern" = 'UPDATE' THEN 'update'
                    WHEN "MatchType" = 'prefix' AND "Pattern" = 'DELETE' THEN 'delete'
                    WHEN "MatchType" = 'regex'
                         AND "Pattern" LIKE '^(CREATE|ALTER|DROP|TRUNCATE|RENAME)%' THEN 'ddl'
                END
                WHERE "Builtin" = 1;
                """);
            migrationBuilder.Sql("""
                DELETE FROM "RoutingRules"
                WHERE "Builtin" = 1 AND ("BuiltinKey" IS NULL OR "Enabled" = 1);
                """);

            migrationBuilder.CreateIndex(
                name: "ux_routing_rules_project_builtin",
                table: "RoutingRules",
                columns: new[] { "ProjectId", "BuiltinKey" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_routing_rules_project_builtin",
                table: "RoutingRules");

            migrationBuilder.DropColumn(
                name: "BuiltinKey",
                table: "RoutingRules");
        }
    }
}
