using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MediaServer.Api.Data.Migrations;

/// <inheritdoc />
public partial class _20261214075240_PersistTranscodeImport : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ImportDueAt",
            table: "TranscodeJobs",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ImportFailures",
            table: "TranscodeJobs",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        // Earlier conversions (kind 0) and extractions (kind 1) did not mark imported jobs.
        // Backfill confirmed imports only. An unmatched entry may have been deliberately
        // removed or renamed, so never enqueue historical completions for another import.
        migrationBuilder.Sql("""
            UPDATE TranscodeJobs AS j SET OutputImported = 1
            WHERE State = 2 AND OutputImported = 0 AND OutputMountLabel IS NULL AND (
                (Kind = 0 AND EXISTS (
                    SELECT 1 FROM MediaSources s
                    WHERE s.MediaItemId = j.MediaItemId AND s.Path = j.OutputPath
                )) OR
                (Kind = 1 AND EXISTS (SELECT 1 FROM TranscodeJobOutputs o WHERE o.TranscodeJobId = j.Id)
                    AND NOT EXISTS (
                        SELECT 1 FROM TranscodeJobOutputs o
                        WHERE o.TranscodeJobId = j.Id AND NOT EXISTS (
                            SELECT 1 FROM MediaStreams s
                            WHERE s.MediaSourceId = j.MediaSourceId AND s.IsExternal = 1 AND s.ExternalPath = o.RelativePath
                        )
                    )
                )
            );
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("UPDATE TranscodeJobs SET State = 2, CompletedAt = ImportDueAt WHERE ImportDueAt IS NOT NULL AND State = 1");

        migrationBuilder.DropColumn(
            name: "ImportDueAt",
            table: "TranscodeJobs");

        migrationBuilder.DropColumn(
            name: "ImportFailures",
            table: "TranscodeJobs");
    }
}
