using HyperWhisper.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HyperWhisper.Migrations;

/// <summary>
/// Saves the transcription model with each new history row (route, vendor, model id and name), so
/// history can draw the provider logo, the model and the route badge. Older rows stay null.
/// </summary>
[DbContext(typeof(HyperWhisperDbContext))]
[Migration("20261215120000_AddTranscriptionModelLabel")]
public sealed class AddTranscriptionModelLabel : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "TranscriptionRoute",
            table: "Transcripts",
            type: "TEXT",
            nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "TranscriptionVendor",
            table: "Transcripts",
            type: "TEXT",
            nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "TranscriptionModelId",
            table: "Transcripts",
            type: "TEXT",
            nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "TranscriptionModelName",
            table: "Transcripts",
            type: "TEXT",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "TranscriptionRoute",
            table: "Transcripts");
        migrationBuilder.DropColumn(
            name: "TranscriptionVendor",
            table: "Transcripts");
        migrationBuilder.DropColumn(
            name: "TranscriptionModelId",
            table: "Transcripts");
        migrationBuilder.DropColumn(
            name: "TranscriptionModelName",
            table: "Transcripts");
    }
}
