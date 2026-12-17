using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LANCommander.Radar.Data.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class DiscordStatusMessages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Plugin_Radar_DiscordStatusMessages",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    GuildId = table.Column<long>(type: "INTEGER", nullable: false),
                    ChannelId = table.Column<long>(type: "INTEGER", nullable: false),
                    MessageId = table.Column<long>(type: "INTEGER", nullable: false),
                    Protocol = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Game = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    EndPoint = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    CreatedBy = table.Column<long>(type: "INTEGER", nullable: false),
                    Created = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_DiscordStatusMessages", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Plugin_Radar_DiscordStatusMessages_MessageId",
                table: "Plugin_Radar_DiscordStatusMessages",
                column: "MessageId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Plugin_Radar_DiscordStatusMessages");
        }
    }
}
