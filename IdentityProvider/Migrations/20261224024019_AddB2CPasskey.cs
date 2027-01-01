using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IdentityProvider.Migrations
{
    /// <inheritdoc />
    public partial class AddB2CPasskey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "registration_context",
                table: "webauthn_challenge",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "auth_method",
                table: "authorization_code",
                type: "varchar(32)",
                unicode: false,
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "b2c_passkey_credential",
                columns: table => new
                {
                    id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ecauth_subject = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    credential_id = table.Column<byte[]>(type: "varbinary(900)", nullable: false),
                    public_key = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    sign_count = table.Column<long>(type: "bigint", nullable: false),
                    device_name = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: true),
                    aa_guid = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    transports = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    resident_key = table.Column<bool>(type: "bit", nullable: true),
                    client_id = table.Column<int>(type: "int", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    last_used_at = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_b2c_passkey_credential", x => x.id);
                    table.ForeignKey(
                        name: "FK_b2c_passkey_credential_client_client_id",
                        column: x => x.client_id,
                        principalTable: "client",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_b2c_passkey_credential_ecauth_user_ecauth_subject",
                        column: x => x.ecauth_subject,
                        principalTable: "ecauth_user",
                        principalColumn: "subject",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_b2c_passkey_credential_client_id",
                table: "b2c_passkey_credential",
                column: "client_id");

            migrationBuilder.CreateIndex(
                name: "IX_b2c_passkey_credential_credential_id",
                table: "b2c_passkey_credential",
                column: "credential_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_b2c_passkey_credential_ecauth_subject",
                table: "b2c_passkey_credential",
                column: "ecauth_subject");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "b2c_passkey_credential");

            migrationBuilder.DropColumn(
                name: "registration_context",
                table: "webauthn_challenge");

            migrationBuilder.DropColumn(
                name: "auth_method",
                table: "authorization_code");
        }
    }
}
