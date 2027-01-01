using System.Text.Json;

namespace IdentityProvider.Services
{
    /// <summary>Google。sub は Google アカウント全体で一意なので、名前空間は <c>google</c> の 1 つだけ。</summary>
    public class GoogleUserNormalizer : OidcUserNormalizer
    {
        public const string SubjectNamespace = "google";

        public override bool IsValidSubjectNamespace(string? subjectNamespace) => subjectNamespace == SubjectNamespace;

        /// <summary>
        /// <c>email_verified</c> に加えて、Google がそのメールアドレスの管理者であること（@gmail.com、または
        /// Google Workspace を示す <c>hd</c> がある）を求める。それ以外は、確認後に所有者が変わっていても
        /// true のままになりうると Google が明記しており、統合に使うと別人のアカウントに入れてしまう。
        /// https://developers.google.com/identity/gsi/web/guides/verify-google-id-token
        /// </summary>
        protected override bool IsEmailVerified(JsonElement userinfo, string email) =>
            base.IsEmailVerified(userinfo, email)
            && (email.EndsWith("@gmail.com", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrWhiteSpace(GetString(userinfo, "hd")));
    }
}
