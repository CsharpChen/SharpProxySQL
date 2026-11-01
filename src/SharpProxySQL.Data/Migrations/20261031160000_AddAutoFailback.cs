using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SharpProxySQL.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAutoFailback : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "FailbackPending",
                table: "Connections",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "AutoFailback",
                table: "FailoverConfigs",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<int>(
                name: "FailbackDelaySec",
                table: "FailoverConfigs",
                type: "INTEGER",
                nullable: false,
                defaultValue: 120);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FailbackPending",
                table: "Connections");

            migrationBuilder.DropColumn(
                name: "AutoFailback",
                table: "FailoverConfigs");

            migrationBuilder.DropColumn(
                name: "FailbackDelaySec",
                table: "FailoverConfigs");
        }
    }
}
