using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Koma.Manga.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Unificaciones : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AutoReady",
                table: "Series",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "UnifiedIntoId",
                table: "Series",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "UnifyOrder",
                table: "Series",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_Series_UnifiedIntoId",
                table: "Series",
                column: "UnifiedIntoId");

            migrationBuilder.AddForeignKey(
                name: "FK_Series_Series_UnifiedIntoId",
                table: "Series",
                column: "UnifiedIntoId",
                principalTable: "Series",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Series_Series_UnifiedIntoId",
                table: "Series");

            migrationBuilder.DropIndex(
                name: "IX_Series_UnifiedIntoId",
                table: "Series");

            migrationBuilder.DropColumn(
                name: "AutoReady",
                table: "Series");

            migrationBuilder.DropColumn(
                name: "UnifiedIntoId",
                table: "Series");

            migrationBuilder.DropColumn(
                name: "UnifyOrder",
                table: "Series");
        }
    }
}
