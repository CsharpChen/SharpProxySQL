using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SharpProxySQL.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddReplicationSyncHost : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SyncHost",
                table: "ReplicationRelations",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SyncHost",
                table: "ReplicationRelations");
        }
    }
}
