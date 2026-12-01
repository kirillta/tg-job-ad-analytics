using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TgJobAdAnalytics.Data;

namespace TgJobAdAnalytics.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261201000000_CacheJobAdClassifications")]
public sealed class CacheJobAdClassifications : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "JobAdClassifications",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                IsJobAd = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_JobAdClassifications", x => x.Id));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropTable("JobAdClassifications");
}
