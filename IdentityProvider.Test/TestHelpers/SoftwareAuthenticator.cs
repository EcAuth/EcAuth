using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.AspNetCore.WebUtilities;

namespace IdentityProvider.Test.TestHelpers
{
    /// <summary>
    /// Fido2 を差し替えずに検証を通すためのソフトウェア認証器（ES256、attestation は none）。
    /// </summary>
    public sealed class SoftwareAuthenticator(string rpId)
    {
        private const byte UserPresent = 0x01, UserVerified = 0x04, AttestedCredentialData = 0x40;

        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public byte[] CredentialId { get; } = RandomNumberGenerator.GetBytes(16);
        public Guid AaGuid { get; } = Guid.NewGuid();

        public AuthenticatorAttestationRawResponse Attest(byte[] challenge, bool userVerified)
        {
            var idLength = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(idLength, (ushort)CredentialId.Length);
            var key = _key.ExportParameters(false);
            byte[] coseKey =
                [0xA5, 0x01, 0x02, 0x03, 0x26, 0x20, 0x01, 0x21, 0x58, 0x20, .. key.Q.X!, 0x22, 0x58, 0x20, .. key.Q.Y!];
            byte[] authData =
            [
                .. AuthData(AttestedCredentialData, userVerified, 0),
                .. AaGuid.ToByteArray(bigEndian: true), .. idLength, .. CredentialId, .. coseKey
            ];
            return new AuthenticatorAttestationRawResponse
            {
                Id = WebEncoders.Base64UrlEncode(CredentialId),
                RawId = CredentialId,
                Type = PublicKeyCredentialType.PublicKey,
                Response = new AuthenticatorAttestationRawResponse.AttestationResponse
                {
                    AttestationObject =
                    [
                        0xA3,
                        0x63, .. "fmt"u8, 0x64, .. "none"u8,
                        0x67, .. "attStmt"u8, 0xA0,
                        0x68, .. "authData"u8, 0x58, (byte)authData.Length, .. authData
                    ],
                    ClientDataJson = ClientData("webauthn.create", challenge)
                },
                ClientExtensionResults = new AuthenticationExtensionsClientOutputs()
            };
        }

        public AuthenticatorAssertionRawResponse Assert(byte[] challenge, string userHandle, bool userVerified)
        {
            var authData = AuthData(0, userVerified, 1);
            var clientData = ClientData("webauthn.get", challenge);
            byte[] signed = [.. authData, .. SHA256.HashData(clientData)];
            return new AuthenticatorAssertionRawResponse
            {
                Id = WebEncoders.Base64UrlEncode(CredentialId),
                RawId = CredentialId,
                Type = PublicKeyCredentialType.PublicKey,
                Response = new AuthenticatorAssertionRawResponse.AssertionResponse
                {
                    AuthenticatorData = authData,
                    ClientDataJson = clientData,
                    Signature = _key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence),
                    UserHandle = Encoding.UTF8.GetBytes(userHandle)
                },
                ClientExtensionResults = new AuthenticationExtensionsClientOutputs()
            };
        }

        private byte[] AuthData(byte flags, bool userVerified, uint signCount)
        {
            var counter = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(counter, signCount);
            flags |= UserPresent;
            if (userVerified)
            {
                flags |= UserVerified;
            }
            return [.. SHA256.HashData(Encoding.UTF8.GetBytes(rpId)), flags, .. counter];
        }

        private byte[] ClientData(string type, byte[] challenge) =>
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                type,
                challenge = WebEncoders.Base64UrlEncode(challenge),
                origin = $"https://{rpId}",
                crossOrigin = false
            });
    }
}
