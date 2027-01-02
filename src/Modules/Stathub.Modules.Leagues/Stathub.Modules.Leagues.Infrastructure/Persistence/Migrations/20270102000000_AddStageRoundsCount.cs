using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Stathub.Modules.Leagues.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddStageRoundsCount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RoundsCount",
                schema: "leagues",
                table: "stages",
                type: "integer",
                nullable: true);

            migrationBuilder.Sql("""UPDATE leagues.stages SET "RoundsCount" = 1 WHERE "FormatType" = 0""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RoundsCount",
                schema: "leagues",
                table: "stages");
        }
    }
}
