using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Koma.Manga.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class IndiceTarjetas : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LocalChapters_SeriesId",
                table: "LocalChapters");

            migrationBuilder.CreateIndex(
                name: "IX_LocalChapters_Cards",
                table: "LocalChapters",
                columns: new[] { "SeriesId", "State", "Root", "ChapterVersionId", "Bytes", "ModifiedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LocalChapters_Cards",
                table: "LocalChapters");

            migrationBuilder.CreateIndex(
                name: "IX_LocalChapters_SeriesId",
                table: "LocalChapters",
                column: "SeriesId");
        }
    }
}
