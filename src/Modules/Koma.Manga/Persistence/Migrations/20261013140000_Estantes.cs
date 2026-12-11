using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Koma.Manga.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Estantes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CustomCover",
                table: "Series",
                type: "TEXT",
                maxLength: 600,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Bookcases",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Material = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Led = table.Column<bool>(type: "INTEGER", nullable: false),
                    LedColor = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    ChaptersPerVolume = table.Column<int>(type: "INTEGER", nullable: false),
                    Order = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Bookcases", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "BookcaseSeries",
                columns: table => new
                {
                    BookcaseId = table.Column<int>(type: "INTEGER", nullable: false),
                    SeriesId = table.Column<int>(type: "INTEGER", nullable: false),
                    Order = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BookcaseSeries", x => new { x.BookcaseId, x.SeriesId });
                    table.ForeignKey(
                        name: "FK_BookcaseSeries_Bookcases_BookcaseId",
                        column: x => x.BookcaseId,
                        principalTable: "Bookcases",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_BookcaseSeries_Series_SeriesId",
                        column: x => x.SeriesId,
                        principalTable: "Series",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BookcaseSeries_SeriesId",
                table: "BookcaseSeries",
                column: "SeriesId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BookcaseSeries");

            migrationBuilder.DropTable(
                name: "Bookcases");

            migrationBuilder.DropColumn(
                name: "CustomCover",
                table: "Series");
        }
    }
}
