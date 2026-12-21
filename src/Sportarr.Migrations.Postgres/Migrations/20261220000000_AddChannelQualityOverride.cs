using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sportarr.Api.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddChannelQualityOverride : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "QualityScoreIsManual",
                table: "IptvChannels",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "MeasuredAt",
                table: "IptvChannels",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "MeasuredBitRate",
                table: "IptvChannels",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "MeasuredFrameRate",
                table: "IptvChannels",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MeasuredHeight",
                table: "IptvChannels",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "QualityScoreIsManual",
                table: "IptvChannels");

            migrationBuilder.DropColumn(
                name: "MeasuredAt",
                table: "IptvChannels");

            migrationBuilder.DropColumn(
                name: "MeasuredBitRate",
                table: "IptvChannels");

            migrationBuilder.DropColumn(
                name: "MeasuredFrameRate",
                table: "IptvChannels");

            migrationBuilder.DropColumn(
                name: "MeasuredHeight",
                table: "IptvChannels");
        }
    }
}
