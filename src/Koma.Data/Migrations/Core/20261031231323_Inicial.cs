using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Koma.Data.Migrations.Core
{
    /// <inheritdoc />
    public partial class Inicial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AdaptationRanges",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    AnimeExternalId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Entry = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    FromChapter = table.Column<double>(type: "REAL", nullable: false),
                    ToChapter = table.Column<double>(type: "REAL", nullable: true),
                    Origin = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdaptationRanges", x => x.Id);
                    table.CheckConstraint("CK_AdaptationRanges_Chapters", "\"FromChapter\" >= 0 AND (\"ToChapter\" IS NULL OR \"ToChapter\" >= \"FromChapter\")");
                });

            migrationBuilder.CreateTable(
                name: "Bookmarks",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    Module = table.Column<string>(type: "TEXT", maxLength: 24, nullable: true),
                    SeriesId = table.Column<long>(type: "INTEGER", nullable: true),
                    ChapterId = table.Column<long>(type: "INTEGER", nullable: true),
                    FilePath = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true, collation: "NOCASE"),
                    Page = table.Column<int>(type: "INTEGER", nullable: false),
                    Note = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Bookmarks", x => x.Id);
                    table.CheckConstraint("CK_Bookmarks_Page", "\"Page\" >= 1");
                    table.CheckConstraint("CK_Bookmarks_Target", "(\"Kind\" = 'File' AND \"FilePath\" IS NOT NULL AND \"Module\" IS NULL AND \"ChapterId\" IS NULL AND \"SeriesId\" IS NULL) OR (\"Kind\" = 'Chapter' AND \"FilePath\" IS NULL AND \"Module\" IS NOT NULL AND \"ChapterId\" IS NOT NULL)");
                });

            migrationBuilder.CreateTable(
                name: "ExternalIds",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Module = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    LocalId = table.Column<long>(type: "INTEGER", nullable: false),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    ExternalId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExternalIds", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ReaderPreferences",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Scope = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    Module = table.Column<string>(type: "TEXT", maxLength: 24, nullable: true),
                    SeriesId = table.Column<long>(type: "INTEGER", nullable: true),
                    FilePath = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true, collation: "NOCASE"),
                    Mode = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    Direction = table.Column<string>(type: "TEXT", maxLength: 8, nullable: true),
                    Fit = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    Extra = table.Column<string>(type: "TEXT", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReaderPreferences", x => x.Id);
                    table.CheckConstraint("CK_ReaderPreferences_Target", "(\"Scope\" = 'File' AND \"FilePath\" IS NOT NULL AND \"Module\" IS NULL AND \"SeriesId\" IS NULL) OR (\"Scope\" = 'Series' AND \"FilePath\" IS NULL AND \"Module\" IS NOT NULL AND \"SeriesId\" IS NOT NULL)");
                });

            migrationBuilder.CreateTable(
                name: "RecentItems",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    Module = table.Column<string>(type: "TEXT", maxLength: 24, nullable: true),
                    SeriesId = table.Column<long>(type: "INTEGER", nullable: true),
                    ChapterId = table.Column<long>(type: "INTEGER", nullable: true),
                    FilePath = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true, collation: "NOCASE"),
                    Title = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Page = table.Column<int>(type: "INTEGER", nullable: true),
                    PageCount = table.Column<int>(type: "INTEGER", nullable: true),
                    OpenedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RecentItems", x => x.Id);
                    table.CheckConstraint("CK_RecentItems_Target", "(\"Kind\" = 'File' AND \"FilePath\" IS NOT NULL AND \"Module\" IS NULL AND \"ChapterId\" IS NULL AND \"SeriesId\" IS NULL) OR (\"Kind\" = 'Chapter' AND \"FilePath\" IS NULL AND \"Module\" IS NOT NULL AND \"ChapterId\" IS NOT NULL)");
                });

            migrationBuilder.CreateTable(
                name: "Settings",
                columns: table => new
                {
                    Key = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Value = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Settings", x => x.Key);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AdaptationRanges_AnimeExternalId_Entry",
                table: "AdaptationRanges",
                columns: new[] { "AnimeExternalId", "Entry" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Bookmarks_FilePath_Page",
                table: "Bookmarks",
                columns: new[] { "FilePath", "Page" },
                unique: true,
                filter: "\"FilePath\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Bookmarks_Module_ChapterId_Page",
                table: "Bookmarks",
                columns: new[] { "Module", "ChapterId", "Page" },
                unique: true,
                filter: "\"ChapterId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Bookmarks_Module_SeriesId",
                table: "Bookmarks",
                columns: new[] { "Module", "SeriesId" });

            migrationBuilder.CreateIndex(
                name: "IX_ExternalIds_Module_LocalId_Provider",
                table: "ExternalIds",
                columns: new[] { "Module", "LocalId", "Provider" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ExternalIds_Provider_ExternalId",
                table: "ExternalIds",
                columns: new[] { "Provider", "ExternalId" });

            migrationBuilder.CreateIndex(
                name: "IX_ReaderPreferences_FilePath",
                table: "ReaderPreferences",
                column: "FilePath",
                unique: true,
                filter: "\"FilePath\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ReaderPreferences_Module_SeriesId",
                table: "ReaderPreferences",
                columns: new[] { "Module", "SeriesId" },
                unique: true,
                filter: "\"SeriesId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RecentItems_FilePath",
                table: "RecentItems",
                column: "FilePath",
                unique: true,
                filter: "\"FilePath\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RecentItems_Module_ChapterId",
                table: "RecentItems",
                columns: new[] { "Module", "ChapterId" },
                unique: true,
                filter: "\"ChapterId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RecentItems_OpenedAt",
                table: "RecentItems",
                column: "OpenedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AdaptationRanges");

            migrationBuilder.DropTable(
                name: "Bookmarks");

            migrationBuilder.DropTable(
                name: "ExternalIds");

            migrationBuilder.DropTable(
                name: "ReaderPreferences");

            migrationBuilder.DropTable(
                name: "RecentItems");

            migrationBuilder.DropTable(
                name: "Settings");
        }
    }
}
