using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Koma.Manga.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TituloCapituloLocal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Title",
                table: "LocalChapters",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Title",
                table: "LocalChapters");
        }
    }
}
