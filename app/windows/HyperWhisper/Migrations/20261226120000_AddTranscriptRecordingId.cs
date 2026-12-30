using HyperWhisper.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HyperWhisper.Migrations;

/// <summary>
/// Adds the random id one recording keeps on every HyperWhisper Cloud request until its final text
/// is saved. Older rows stay null.
/// </summary>
[DbContext(typeof(HyperWhisperDbContext))]
[Migration("20261226120000_AddTranscriptRecordingId")]
public sealed class AddTranscriptRecordingId : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "RecordingId",
            table: "Transcripts",
            type: "TEXT",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "RecordingId",
            table: "Transcripts");
    }
}
