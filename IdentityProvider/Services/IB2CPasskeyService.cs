using Fido2NetLib;
using IdentityProvider.Exceptions;
using IdentityProvider.Models;

namespace IdentityProvider.Services
{
    /// <summary>
    /// B2C（EC サイトの顧客）のパスキーの登録とログイン（EcAuth#602）。
    /// 呼び出し元が Client を認証・特定してから呼ぶ。受け付けられない要求は <see cref="B2CPasskeyException"/> を投げる。
    /// </summary>
    public interface IB2CPasskeyService
    {
        public sealed class RegistrationOptionsRequest
        {
            public required string RpId { get; init; }
            /// <summary>EC-CUBE の会員 ID（接頭辞なし）。</summary>
            public required string CustomerId { get; init; }
            public required string Email { get; init; }
            /// <summary>会員が確認メールのリンクを開いて、このメールアドレスを確認済みか。</summary>
            public bool EmailVerified { get; init; }
            public string? DisplayName { get; init; }
        }

        public sealed record RegistrationOptionsResult(string SessionId, CredentialCreateOptions Options);
        public sealed record RegistrationResult(string Subject, string CredentialId);
        public sealed record AuthenticationOptionsResult(string SessionId, AssertionOptions Options);

        Task<RegistrationOptionsResult> CreateRegistrationOptionsAsync(Client client, RegistrationOptionsRequest request);

        /// <summary>登録を検証し、ユーザー・識別子・パスキーをまとめて保存する。</summary>
        Task<RegistrationResult> VerifyRegistrationAsync(
            Client client, string sessionId, AuthenticatorAttestationRawResponse response, string? deviceName);

        Task<AuthenticationOptionsResult> CreateAuthenticationOptionsAsync(Client client, string rpId);

        /// <returns>ログインしたユーザーの subject。</returns>
        Task<string> VerifyAuthenticationAsync(Client client, string sessionId, AuthenticatorAssertionRawResponse response);
    }
}
