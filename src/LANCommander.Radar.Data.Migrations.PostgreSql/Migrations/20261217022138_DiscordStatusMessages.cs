using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace LANCommander.Radar.Data.Migrations.PostgreSql.Migrations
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
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    GuildId = table.Column<long>(type: "bigint", nullable: false),
                    ChannelId = table.Column<long>(type: "bigint", nullable: false),
                    MessageId = table.Column<long>(type: "bigint", nullable: false),
                    Protocol = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Game = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    EndPoint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedBy = table.Column<long>(type: "bigint", nullable: false),
                    Created = table.Column<long>(type: "bigint", nullable: false)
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
