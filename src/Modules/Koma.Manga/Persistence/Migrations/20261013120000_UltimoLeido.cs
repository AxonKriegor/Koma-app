using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Koma.Manga.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class UltimoLeido : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ViewedAt",
                table: "ReadingPositions",
                type: "TEXT",
                nullable: true);

            // Las posiciones que ya había vienen del lector (o de la versión nativa): cuentan como leídas en su fecha.
            migrationBuilder.Sql("UPDATE \"ReadingPositions\" SET \"ViewedAt\" = \"UpdatedAt\";");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ViewedAt",
                table: "ReadingPositions");
        }
    }
}
