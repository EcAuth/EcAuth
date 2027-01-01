namespace IdentityProvider.Models
{
    /// <summary>
    /// 外部IdPから取得したユーザー情報を統一的に扱うためのモデル
    /// </summary>
    public class ExternalUserInfo
    {
        /// <summary>
        /// 外部IdPのユーザーID
        /// </summary>
        public string Subject { get; set; } = string.Empty;

        /// <summary>
        /// メールアドレス（オプション）
        /// </summary>
        public string? Email { get; set; }

        /// <summary>
        /// メールアドレスを確認済みとして扱ってよいか。IdP の <c>email_verified</c> を基に、
        /// IdP ごとの normalizer が決める。表明が無いときは false。確認済みメールアドレス同士だけ自動で統合する（EcAuthDocs#122）。
        /// </summary>
        public bool EmailVerified { get; set; }
    }
}
