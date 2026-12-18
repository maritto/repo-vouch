using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RepoVouch.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddModelReviews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReviewIdsJson",
                table: "reports",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Models",
                table: "check_requests",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "model_reviews",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    RepositoryId = table.Column<string>(type: "text", nullable: false),
                    CommitSha = table.Column<string>(type: "text", nullable: false),
                    CheckRequestId = table.Column<string>(type: "text", nullable: true),
                    ModelId = table.Column<string>(type: "text", nullable: false),
                    Provider = table.Column<string>(type: "text", nullable: false),
                    Model = table.Column<string>(type: "text", nullable: true),
                    Status = table.Column<string>(type: "text", nullable: false),
                    Verdict = table.Column<string>(type: "text", nullable: true),
                    Summary = table.Column<string>(type: "text", nullable: true),
                    Coverage = table.Column<string>(type: "text", nullable: true),
                    FilesReviewed = table.Column<int>(type: "integer", nullable: false),
                    FilesSkipped = table.Column<int>(type: "integer", nullable: false),
                    ReasonsJson = table.Column<string>(type: "text", nullable: false),
                    SkippedJson = table.Column<string>(type: "text", nullable: false),
                    FailureCode = table.Column<string>(type: "text", nullable: true),
                    FailureMessage = table.Column<string>(type: "text", nullable: true),
                    EngineVersion = table.Column<string>(type: "text", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_model_reviews", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_model_reviews_CheckRequestId",
                table: "model_reviews",
                column: "CheckRequestId");

            migrationBuilder.CreateIndex(
                name: "IX_model_reviews_RepositoryId_CommitSha_ModelId",
                table: "model_reviews",
                columns: new[] { "RepositoryId", "CommitSha", "ModelId" });

            migrationBuilder.CreateIndex(
                name: "IX_model_reviews_RepositoryId_FinishedAt_Id",
                table: "model_reviews",
                columns: new[] { "RepositoryId", "FinishedAt", "Id" });

            // Every report made before multi-model support was one review by one model: store that review as a model review
            // (same ULID, rev_ prefix) and make it the report's only member (SM 6.8). The model ID is the model that answered.
            migrationBuilder.Sql("""
                INSERT INTO model_reviews ("Id", "RepositoryId", "CommitSha", "CheckRequestId", "ModelId", "Provider", "Model", "Status", "Verdict",
                    "Summary", "Coverage", "FilesReviewed", "FilesSkipped", "ReasonsJson", "SkippedJson", "FailureCode", "FailureMessage",
                    "EngineVersion", "StartedAt", "FinishedAt")
                SELECT 'rev_' || substr(r."Id", 5), r."RepositoryId", r."CommitSha",
                    (SELECT c."Id" FROM check_requests c WHERE c."ReportId" = r."Id" ORDER BY c."CreatedAt" LIMIT 1),
                    r."Model", 'anthropic', r."Model", 'Completed', r."Verdict", r."Summary", r."Coverage", r."FilesReviewed", r."FilesSkipped",
                    r."ReasonsJson", r."SkippedJson", NULL, NULL, r."EngineVersion", r."StartedAt", r."CompletedAt"
                FROM reports r;
                UPDATE reports SET "ReviewIdsJson" = '["rev_' || substr("Id", 5) || '"]';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "model_reviews");

            migrationBuilder.DropColumn(
                name: "ReviewIdsJson",
                table: "reports");

            migrationBuilder.DropColumn(
                name: "Models",
                table: "check_requests");
        }
    }
}
