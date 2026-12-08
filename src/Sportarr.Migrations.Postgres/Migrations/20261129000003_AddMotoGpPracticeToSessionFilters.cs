using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sportarr.Api.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddMotoGpPracticeToSessionFilters : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE "Leagues"
                SET "MonitoredSessionTypes" = "MonitoredSessionTypes" || ',Practice'
                WHERE ("Name" ILIKE '%MotoGP%' OR "Name" ILIKE '%Moto2%' OR "Name" ILIKE '%Moto3%')
                  AND ',' || "MonitoredSessionTypes" || ',' ILIKE '%,Practice 1,%'
                  AND ',' || "MonitoredSessionTypes" || ',' NOT ILIKE '%,Practice,%';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Keep the Practice the user may have unticked after the migration ran.
        }
    }
}
