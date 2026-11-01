using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SharpProxySQL.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddOldMasterRejoin : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SyncPasswordCipher",
                table: "ReplicationRelations",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PendingRejoin",
                table: "Connections",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "RejoinMessage",
                table: "Connections",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SyncPasswordCipher",
                table: "ReplicationRelations");

            migrationBuilder.DropColumn(
                name: "PendingRejoin",
                table: "Connections");

            migrationBuilder.DropColumn(
                name: "RejoinMessage",
                table: "Connections");
        }
    }
}
