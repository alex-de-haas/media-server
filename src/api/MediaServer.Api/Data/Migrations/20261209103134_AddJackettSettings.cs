using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MediaServer.Api.Data.Migrations;

/// <inheritdoc />
public partial class _20261209103134_AddJackettSettings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "JackettSettings",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false),
                BaseUrl = table.Column<string>(type: "TEXT", nullable: false),
                CredentialRevision = table.Column<string>(type: "TEXT", nullable: false),
                All = table.Column<bool>(type: "INTEGER", nullable: false),
                SelectedIds = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_JackettSettings", x => x.Id);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "JackettSettings");
    }
}
