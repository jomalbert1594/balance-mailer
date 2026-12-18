using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace BalanceEmailer.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BusinessPartnerIndices",
                columns: table => new
                {
                    CardCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DatabaseName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    LastTracked = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastSent = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BusinessPartnerIndices", x => new { x.CardCode, x.DatabaseName });
                });

            migrationBuilder.CreateTable(
                name: "SOAHeaders",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    DatabaseName = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CompanyName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    CompanyAddress = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    BankAccountName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    BankAccountNumber = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    BankAddress = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    BankName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    DateIssued = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SoaType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CardCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CustomerName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    CustomerAddress = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    CustomerContactNo = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    CustomerEmail = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    TotalDue = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    TotalBalance = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RetryCount = table.Column<int>(type: "integer", nullable: false),
                    LastError = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    RenderDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    SentDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FailedDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DeletedDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SOAHeaders", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SOAItems",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    OrderNo = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DeliveryDate = table.Column<DateOnly>(type: "date", nullable: false),
                    DueDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Status = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    TotalAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Balance = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    SoaHeaderId = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SOAItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SOAItems_SOAHeaders_SoaHeaderId",
                        column: x => x.SoaHeaderId,
                        principalTable: "SOAHeaders",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SOAHeaders_DatabaseName_CardCode",
                table: "SOAHeaders",
                columns: new[] { "DatabaseName", "CardCode" },
                unique: true,
                filter: "\"Status\" IN ('Compiled', 'Rendered')");

            migrationBuilder.CreateIndex(
                name: "IX_SOAHeaders_Status_DatabaseName_Id",
                table: "SOAHeaders",
                columns: new[] { "Status", "DatabaseName", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_SOAHeaders_Status_Id",
                table: "SOAHeaders",
                columns: new[] { "Status", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_SOAItems_SoaHeaderId",
                table: "SOAItems",
                column: "SoaHeaderId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BusinessPartnerIndices");

            migrationBuilder.DropTable(
                name: "SOAItems");

            migrationBuilder.DropTable(
                name: "SOAHeaders");
        }
    }
}
