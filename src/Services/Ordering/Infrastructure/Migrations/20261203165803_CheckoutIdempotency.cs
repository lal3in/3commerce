using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Ordering.Infrastructure.Migrations;

/// <inheritdoc />
public partial class CheckoutIdempotency : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "AuthorizePaymentJson",
            schema: "ordering",
            table: "CheckoutAttempts",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "CartId",
            schema: "ordering",
            table: "CheckoutAttempts",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "IdempotencyKey",
            schema: "ordering",
            table: "CheckoutAttempts",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_CheckoutAttempts_CartId_IdempotencyKey",
            schema: "ordering",
            table: "CheckoutAttempts",
            columns: new[] { "CartId", "IdempotencyKey" },
            unique: true,
            filter: "\"IdempotencyKey\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_CheckoutAttempts_CartId_IdempotencyKey",
            schema: "ordering",
            table: "CheckoutAttempts");

        migrationBuilder.DropColumn(
            name: "AuthorizePaymentJson",
            schema: "ordering",
            table: "CheckoutAttempts");

        migrationBuilder.DropColumn(
            name: "CartId",
            schema: "ordering",
            table: "CheckoutAttempts");

        migrationBuilder.DropColumn(
            name: "IdempotencyKey",
            schema: "ordering",
            table: "CheckoutAttempts");
    }
}
