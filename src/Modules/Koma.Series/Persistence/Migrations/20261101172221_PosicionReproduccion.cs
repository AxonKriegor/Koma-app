using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Koma.Series.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PosicionReproduccion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DurationSeconds",
                table: "EpisodeTracking",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PositionSeconds",
                table: "EpisodeTracking",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PositionUpdatedAt",
                table: "EpisodeTracking",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_EpisodeTracking_PositionUpdatedAt",
                table: "EpisodeTracking",
                column: "PositionUpdatedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_EpisodeTracking_PositionUpdatedAt",
                table: "EpisodeTracking");

            migrationBuilder.DropColumn(
                name: "DurationSeconds",
                table: "EpisodeTracking");

            migrationBuilder.DropColumn(
                name: "PositionSeconds",
                table: "EpisodeTracking");

            migrationBuilder.DropColumn(
                name: "PositionUpdatedAt",
                table: "EpisodeTracking");
        }
    }
}
