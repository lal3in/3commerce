using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Payments.Infrastructure.Migrations;

/// <summary>
/// Audit D2 (ADR-0092): a webhook secret signs for one payment account's endpoint or for the platform's, and a payment
/// records the account that settled it. Existing secrets stay platform secrets, except the ones account activation
/// registered (<c>auto: {account name} activated</c>): each is bound to the one account of that name and provider whose
/// endpoint is still registered. An ambiguous name, or an account whose endpoint was disabled, leaves it a platform
/// secret — exactly what it verified before. Existing payments keep no account (NULL): their events verify with a
/// platform secret or a secret of one of their tenant's accounts.
/// </summary>
public partial class WebhookSecretAccountBinding : Migration
{
    public const string BindAutoRegisteredSecretsSql = """
        UPDATE payments."WebhookSecrets" s SET "PaymentAccountId" = m."AccountId"
        FROM (
            SELECT ws."Id" AS "SecretId", (array_agg(a."Id"))[1] AS "AccountId", count(*) AS "Matches"
            FROM payments."WebhookSecrets" ws
            JOIN payments."PaymentAccounts" a
              ON ws."Label" = 'auto: ' || a."Name" || ' activated'
             AND lower(a."Provider") = ws."Provider"
             AND a."WebhookEndpointId" IS NOT NULL
            WHERE ws."PaymentAccountId" IS NULL
            GROUP BY ws."Id"
        ) m
        WHERE s."Id" = m."SecretId" AND m."Matches" = 1;
        """;

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "PaymentAccountId",
            schema: "payments",
            table: "WebhookSecrets",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "PaymentAccountId",
            schema: "payments",
            table: "Payments",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_WebhookSecrets_PaymentAccountId_Active",
            schema: "payments",
            table: "WebhookSecrets",
            columns: new[] { "PaymentAccountId", "Active" });

        migrationBuilder.AddForeignKey(
            name: "FK_WebhookSecrets_PaymentAccounts_PaymentAccountId",
            schema: "payments",
            table: "WebhookSecrets",
            column: "PaymentAccountId",
            principalSchema: "payments",
            principalTable: "PaymentAccounts",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.Sql(BindAutoRegisteredSecretsSql);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_WebhookSecrets_PaymentAccounts_PaymentAccountId",
            schema: "payments",
            table: "WebhookSecrets");

        migrationBuilder.DropIndex(
            name: "IX_WebhookSecrets_PaymentAccountId_Active",
            schema: "payments",
            table: "WebhookSecrets");

        migrationBuilder.DropColumn(
            name: "PaymentAccountId",
            schema: "payments",
            table: "WebhookSecrets");

        migrationBuilder.DropColumn(
            name: "PaymentAccountId",
            schema: "payments",
            table: "Payments");
    }
}
