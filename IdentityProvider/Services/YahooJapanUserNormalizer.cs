namespace IdentityProvider.Services
{
    /// <summary>
    /// Yahoo! JAPAN ID。userinfo（属性取得 API）は OIDC 標準の形で、<c>email_verified</c> は文字列で返る。
    /// sub はアプリを管理するデベロッパー単位なので、名前空間は <c>yahoojp:{デベロッパー単位の識別子}</c>。
    /// </summary>
    public class YahooJapanUserNormalizer : OidcUserNormalizer
    {
        public const string SubjectNamespacePrefix = "yahoojp:";

        public override bool IsValidSubjectNamespace(string? subjectNamespace) =>
            ExternalUserNormalizers.HasPrefixAndValue(subjectNamespace, SubjectNamespacePrefix);
    }
}
