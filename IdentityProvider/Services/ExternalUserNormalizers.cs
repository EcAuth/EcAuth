using IdentityProvider.Models;

namespace IdentityProvider.Services
{
    /// <summary>OpenIdProvider の行に対応する <see cref="IExternalUserNormalizer"/> を選ぶ（EcAuth#62）。</summary>
    public static class ExternalUserNormalizers
    {
        private static readonly IExternalUserNormalizer Default = new OidcUserNormalizer();

        private static readonly IReadOnlyDictionary<string, IExternalUserNormalizer> ByType =
            new Dictionary<string, IExternalUserNormalizer>(StringComparer.Ordinal)
            {
                [ExternalIdpTypes.Google] = new GoogleUserNormalizer(),
                [ExternalIdpTypes.Line] = new LineUserNormalizer(),
                [ExternalIdpTypes.YahooJapan] = new YahooJapanUserNormalizer()
            };

        /// <summary>
        /// 行の設定が正しければ normalizer を返す。種類が未知、または種類に合わない subject_namespace の行は
        /// null を返し、呼び出し側はログインを拒否する。誤った名前空間のままログインさせると issuer_key が
        /// 確定し、後で直したときに同じ人が別ユーザーになるため。
        /// </summary>
        public static IExternalUserNormalizer? Find(OpenIdProvider provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            var normalizer = provider.ProviderType == null
                ? Default
                : ByType.GetValueOrDefault(provider.ProviderType);
            return normalizer?.IsValidSubjectNamespace(provider.SubjectNamespace) == true ? normalizer : null;
        }

        /// <summary>種類のある IdP の名前空間か（表記の揺れも設定漏れとみなし、大文字小文字と空白を無視する）。</summary>
        internal static bool IsReservedNamespace(string subjectNamespace)
        {
            var type = subjectNamespace.Split(':', 2)[0].Trim();
            return ByType.Keys.Contains(type, StringComparer.OrdinalIgnoreCase);
        }

        internal static bool HasPrefixAndValue(string? value, string prefix) =>
            value != null
            && value.StartsWith(prefix, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(value[prefix.Length..]);
    }
}
