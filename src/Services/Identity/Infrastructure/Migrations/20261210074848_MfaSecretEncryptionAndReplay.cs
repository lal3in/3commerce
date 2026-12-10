using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ThreeCommerce.Identity.Infrastructure.Migrations;

/// <inheritdoc />
public partial class MfaSecretEncryptionAndReplay : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // ADR-0085 (audit B6). The schema half: the secret column now holds the AES-GCM envelope, and the last
        // accepted TOTP time step guards against replay. The data half — sealing the existing plaintext secrets —
        // needs Identity's Mfa:SecretKey, which the migrator doesn't hold: MfaSecretSealer runs it at Identity's
        // start (idempotent), and a row is also re-sealed on its next verification.
        migrationBuilder.RenameColumn(
            name: "SecretBase32",
            schema: "identity",
            table: "MfaEnrollments",
            newName: "ProtectedSecret");

        migrationBuilder.AddColumn<long>(
            name: "LastUsedTimeStep",
            schema: "identity",
            table: "MfaEnrollments",
            type: "bigint",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "LastUsedTimeStep",
            schema: "identity",
            table: "MfaEnrollments");

        migrationBuilder.RenameColumn(
            name: "ProtectedSecret",
            schema: "identity",
            table: "MfaEnrollments",
            newName: "SecretBase32");
    }
}
