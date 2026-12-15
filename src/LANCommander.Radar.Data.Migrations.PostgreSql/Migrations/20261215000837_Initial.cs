using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace LANCommander.Radar.Data.Migrations.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Plugin_Radar_ArcadeImages",
                columns: table => new
                {
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    ProfileId = table.Column<int>(type: "integer", nullable: false),
                    Data = table.Column<byte[]>(type: "bytea", nullable: false),
                    Updated = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_ArcadeImages", x => new { x.Kind, x.ProfileId });
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_ArcadeServiceFiles",
                columns: table => new
                {
                    ServiceKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    NameKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Service = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Md5 = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Modified = table.Column<long>(type: "bigint", nullable: false),
                    Content = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_ArcadeServiceFiles", x => new { x.ServiceKey, x.NameKey });
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_ArcadeServiceStates",
                columns: table => new
                {
                    Service = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Hash = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Modified = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_ArcadeServiceStates", x => x.Service);
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_ArcadeUserRooms",
                columns: table => new
                {
                    ChannelKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Channel = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Owner = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Password = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Created = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_ArcadeUserRooms", x => x.ChannelKey);
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_FederationPeers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    Url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    NodeId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_FederationPeers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_GameListContents",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(191)", maxLength: 191, nullable: false),
                    Name = table.Column<string>(type: "character varying(191)", maxLength: 191, nullable: false),
                    Content = table.Column<byte[]>(type: "bytea", nullable: false),
                    Url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Updated = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_GameListContents", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_GameLists",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    Url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Name = table.Column<string>(type: "character varying(191)", maxLength: 191, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_GameLists", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_Games",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    Protocol = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    SecretKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    AlternateSecretKeys = table.Column<string>(type: "text", nullable: false),
                    QueryPort = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_Games", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_GameStats",
                columns: table => new
                {
                    Game = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ProfileId = table.Column<int>(type: "integer", nullable: false),
                    Type = table.Column<int>(type: "integer", nullable: false),
                    Index = table.Column<int>(type: "integer", nullable: false),
                    Data = table.Column<string>(type: "text", nullable: false),
                    Modified = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_GameStats", x => new { x.Game, x.ProfileId, x.Type, x.Index });
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_GpUsers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    Email = table.Column<string>(type: "character varying(191)", maxLength: 191, nullable: false),
                    EmailKey = table.Column<string>(type: "character varying(191)", maxLength: 191, nullable: false),
                    PasswordMd5 = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Created = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_GpUsers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_Settings",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(191)", maxLength: 191, nullable: false),
                    Value = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_Settings", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_State",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(191)", maxLength: 191, nullable: false),
                    Value = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_State", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_Upstreams",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Protocol = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Host = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Port = table.Column<int>(type: "integer", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    Games = table.Column<string>(type: "text", nullable: false),
                    IntervalSeconds = table.Column<int>(type: "integer", nullable: false),
                    Attribution = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    LoginGame = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    OmitGameName = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_Upstreams", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_UpstreamSnapshots",
                columns: table => new
                {
                    Key = table.Column<string>(type: "character varying(191)", maxLength: 191, nullable: false),
                    LastAttempt = table.Column<long>(type: "bigint", nullable: true),
                    BackoffUntil = table.Column<long>(type: "bigint", nullable: true),
                    Games = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_UpstreamSnapshots", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_GpProfiles",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    UserId = table.Column<int>(type: "integer", nullable: false),
                    Nick = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    UniqueNick = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    UniqueNickKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    NamespaceId = table.Column<int>(type: "integer", nullable: false),
                    Info = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_GpProfiles", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Plugin_Radar_GpProfiles_GpUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "Plugin_Radar_GpUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_GpBlocks",
                columns: table => new
                {
                    ProfileId = table.Column<int>(type: "integer", nullable: false),
                    BlockedId = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_GpBlocks", x => new { x.ProfileId, x.BlockedId });
                    table.ForeignKey(
                        name: "FK_Plugin_Radar_GpBlocks_GpProfiles_ProfileId",
                        column: x => x.ProfileId,
                        principalTable: "Plugin_Radar_GpProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_GpBuddies",
                columns: table => new
                {
                    ProfileId = table.Column<int>(type: "integer", nullable: false),
                    BuddyId = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_GpBuddies", x => new { x.ProfileId, x.BuddyId });
                    table.ForeignKey(
                        name: "FK_Plugin_Radar_GpBuddies_GpProfiles_ProfileId",
                        column: x => x.ProfileId,
                        principalTable: "Plugin_Radar_GpProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Plugin_Radar_GpBuddyRequests",
                columns: table => new
                {
                    ProfileId = table.Column<int>(type: "integer", nullable: false),
                    FromProfileId = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Plugin_Radar_GpBuddyRequests", x => new { x.ProfileId, x.FromProfileId });
                    table.ForeignKey(
                        name: "FK_Plugin_Radar_GpBuddyRequests_GpProfiles_ProfileId",
                        column: x => x.ProfileId,
                        principalTable: "Plugin_Radar_GpProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Plugin_Radar_GpProfiles_UniqueNickKey",
                table: "Plugin_Radar_GpProfiles",
                column: "UniqueNickKey");

            migrationBuilder.CreateIndex(
                name: "IX_Plugin_Radar_GpProfiles_UserId",
                table: "Plugin_Radar_GpProfiles",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_Plugin_Radar_GpUsers_EmailKey",
                table: "Plugin_Radar_GpUsers",
                column: "EmailKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Plugin_Radar_ArcadeImages");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_ArcadeServiceFiles");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_ArcadeServiceStates");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_ArcadeUserRooms");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_FederationPeers");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_GameListContents");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_GameLists");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_Games");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_GameStats");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_GpBlocks");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_GpBuddies");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_GpBuddyRequests");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_Settings");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_State");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_Upstreams");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_UpstreamSnapshots");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_GpProfiles");

            migrationBuilder.DropTable(
                name: "Plugin_Radar_GpUsers");
        }
    }
}
