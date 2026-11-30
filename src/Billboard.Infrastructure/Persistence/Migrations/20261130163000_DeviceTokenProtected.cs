using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Billboard.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DeviceTokenProtected : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DeviceTokenProtected",
                table: "Billboards",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DeviceTokenProtected",
                table: "Billboards");
        }
    }
}
