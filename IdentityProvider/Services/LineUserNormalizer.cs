using System.Text.Json;

namespace IdentityProvider.Services
{
    /// <summary>LINE ログイン。sub はプロバイダー単位なので、名前空間は <c>line:{プロバイダー ID}</c>。</summary>
    public class LineUserNormalizer : OidcUserNormalizer
    {
        public const string SubjectNamespacePrefix = "line:";

        /// <summary>
        /// LINE のメールアドレスは userinfo に無く id_token にだけ入る。id_token の検証（EcAuth#585）が
        /// 入るまでは受け取らないので、申請とユーザーの同意が要る email スコープも要求しない。
        /// </summary>
        public override string DefaultScopes => "openid profile";

        public override bool IsValidSubjectNamespace(string? subjectNamespace) =>
            ExternalUserNormalizers.HasPrefixAndValue(subjectNamespace, SubjectNamespacePrefix);

        protected override string? GetEmail(JsonElement userinfo) => null;

        /// <summary>LINE の公式ドキュメントに確認状態の記載が無いため、常に未確認として扱う。</summary>
        protected override bool IsEmailVerified(JsonElement userinfo, string email) => false;
    }
}
