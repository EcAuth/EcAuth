namespace IdentityProvider.Models
{
    /// <summary>
    /// <see cref="EcAuthUserIdentity.IssuerKey"/>（B2C の発行元識別子）の記法（EcAuthDocs#122）。
    ///
    /// | 識別子の種類 | issuer_key | external_id（ハッシュ前） |
    /// |---|---|---|
    /// | ソーシャルログイン | <c>idp:{client_id}:{subject_namespace}</c> | IdP の sub |
    /// | EC-CUBE 会員（Phase 2） | <c>client:{client_id}</c> | <c>customer:{customer_id}</c> |
    ///
    /// ソーシャルログインを OpenIdProvider の行で区切らないのは、Google を共通アプリから自前アプリへ
    /// 切り替えて行が変わっても、同じ人を同じユーザーに解決するため。Client を含めるのは、
    /// ユーザープールが Client 単位で、共通アプリの行を複数の Client が共用しうるため。
    /// <c>client:</c> は B2B の <see cref="B2BIssuerKey.ForClient"/> と同じ記法で、テーブルが
    /// 別なので値が同じでも衝突しない。
    /// </summary>
    public static class B2CIssuerKey
    {
        public const string IdpPrefix = "idp:";

        /// <summary><see cref="OpenIdProvider.SubjectNamespace"/> が無い行の名前空間（行単位）の接頭辞。</summary>
        public const string RowNamespacePrefix = "row:";

        /// <summary>ソーシャルログイン（外部 IdP）の発行元識別子を組み立てる。</summary>
        /// <param name="clientId">ログイン先の B2C Client の <see cref="Client.ClientId"/>。</param>
        /// <param name="provider">ログインに使った OpenIdProvider の行。</param>
        /// <remarks>
        /// マイグレーション AddEcAuthUserIdentity の backfill が同じ値を SQL で組み立てている。
        /// 変えるときは両方を揃える。
        /// </remarks>
        public static string ForIdp(string clientId, OpenIdProvider provider)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
            ArgumentNullException.ThrowIfNull(provider);
            return $"{IdpPrefix}{clientId}:{SubjectNamespaceOf(provider)}";
        }

        private static string SubjectNamespaceOf(OpenIdProvider provider)
        {
            if (!string.IsNullOrWhiteSpace(provider.SubjectNamespace))
            {
                return provider.SubjectNamespace;
            }
            if (provider.Id <= 0)
            {
                throw new ArgumentException("subject_namespace が無い OpenIdProvider は、保存済み（id が正）である必要があります。", nameof(provider));
            }
            return RowNamespacePrefix + provider.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>EC-CUBE 会員など、Client が発行する識別子の発行元識別子を組み立てる。</summary>
        public static string ForClient(string clientId) => B2BIssuerKey.ForClient(clientId);
    }
}
