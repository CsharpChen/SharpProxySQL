using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SharpProxySQL.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddServerPlatform : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 目标 MySQL 平台（Windows/Linux/macOS）：连接列表展示与平台化配置提示使用。
            migrationBuilder.AddColumn<string>(
                name: "ServerPlatform",
                table: "Connections",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ServerPlatform",
                table: "Connections");
        }
    }
}
