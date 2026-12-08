using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sportarr.Api.Migrations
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
                WHERE ("Name" LIKE '%MotoGP%' OR "Name" LIKE '%Moto2%' OR "Name" LIKE '%Moto3%')
                  AND ',' || "MonitoredSessionTypes" || ',' LIKE '%,Practice 1,%'
                  AND ',' || "MonitoredSessionTypes" || ',' NOT LIKE '%,Practice,%';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Keep the Practice the user may have unticked after the migration ran.
        }
    }
}
