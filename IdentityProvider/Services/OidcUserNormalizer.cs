using System.Text.Json;
using IdentityProvider.Models;

namespace IdentityProvider.Services
{
    /// <summary>
    /// OIDC 標準の userinfo を読む normalizer。種類（<see cref="OpenIdProvider.ProviderType"/>）を
    /// 設定していない行に使い、IdP ごとの実装の土台にもなる。
    /// </summary>
    public class OidcUserNormalizer : IExternalUserNormalizer
    {
        public virtual string DefaultScopes => "openid email profile";

        /// <summary>
        /// null なら行単位の <c>row:{id}</c> になる。種類のある IdP の名前空間は認めない。種類の設定漏れを
        /// 通すと、Google などの行にここの緩い確認条件が使われるため。
        /// </summary>
        public virtual bool IsValidSubjectNamespace(string? subjectNamespace) =>
            subjectNamespace == null || !ExternalUserNormalizers.IsReservedNamespace(subjectNamespace);

        public ExternalUserInfo Normalize(JsonElement userinfo)
        {
            if (userinfo.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("userinfo が JSON オブジェクトではありません。");
            }

            var subject = GetString(userinfo, "sub");
            if (string.IsNullOrWhiteSpace(subject))
            {
                throw new InvalidOperationException("userinfo に sub がありません。");
            }

            var email = GetEmail(userinfo);
            return new ExternalUserInfo
            {
                Subject = subject,
                Email = email,
                EmailVerified = !string.IsNullOrWhiteSpace(email) && IsEmailVerified(userinfo, email)
            };
        }

        protected virtual string? GetEmail(JsonElement userinfo) => GetString(userinfo, "email");

        /// <summary>メールアドレスを確認済みとして扱ってよいか。確認済み同士は自動で統合される（EcAuthDocs#122）。</summary>
        protected virtual bool IsEmailVerified(JsonElement userinfo, string email) => IsTrue(userinfo, "email_verified");

        protected static string? GetString(JsonElement userinfo, string name)
        {
            if (!userinfo.TryGetProperty(name, out var value))
            {
                return null;
            }
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null
            };
        }

        /// <summary>
        /// 真偽値のクレームを読む。仕様は JSON の boolean だが、Yahoo! JAPAN ID のように文字列 "true" を
        /// 返す IdP もあるため両方を受け付ける。それ以外（欠落・null・不正値）は false。
        /// </summary>
        protected static bool IsTrue(JsonElement userinfo, string name) =>
            userinfo.TryGetProperty(name, out var value) && value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.String => string.Equals(value.GetString(), "true", StringComparison.OrdinalIgnoreCase),
                _ => false
            };
    }
}
