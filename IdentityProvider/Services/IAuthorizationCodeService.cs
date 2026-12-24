using IdentityProvider.Models;

namespace IdentityProvider.Services
{
    public interface IAuthorizationCodeService
    {
        /// <summary>
        /// 認可コード生成リクエスト
        /// </summary>
        public class AuthorizationCodeRequest
        {
            public string Subject { get; set; } = string.Empty;           // ユーザーID
            public int ClientId { get; set; }             // クライアントID
            public string RedirectUri { get; set; } = string.Empty;       // リダイレクトURI
            public string? Scope { get; set; }            // スコープ（オプション）
            public string? State { get; set; }            // Stateパラメータ（オプション）
            public int ExpirationMinutes { get; set; } = 10; // 有効期限（デフォルト10分）

            /// <summary>
            /// 認可コードに記録する Subject の種別（B2C=0, B2B=1, Account=2）。
            /// 指定しない場合は B2C（外部 IdP フェデレーション）として扱う。
            /// </summary>
            public SubjectType SubjectType { get; set; } = SubjectType.B2C;

            /// <summary>
            /// PKCE (RFC 7636) の code_challenge（オプション）。public client の
            /// 認可リクエストで指定される。null の場合は PKCE なし。
            /// </summary>
            public string? CodeChallenge { get; set; }

            /// <summary>
            /// PKCE の code_challenge_method（"S256" のみサポート）。
            /// CodeChallenge を指定する場合は必須。
            /// </summary>
            public string? CodeChallengeMethod { get; set; }

            /// <summary>
            /// 認証方式（<see cref="MonthlyActiveUserRecorder.AuthMethodB2CPasskey"/> など）。
            /// 省略すると、MAU の記録時に SubjectType から推論する。
            /// </summary>
            public string? AuthMethod { get; set; }
        }

        /// <summary>
        /// 認可コードを生成する
        /// </summary>
        Task<AuthorizationCode> GenerateAuthorizationCodeAsync(AuthorizationCodeRequest request);

        /// <summary>
        /// 認可コードを取得する
        /// </summary>
        Task<AuthorizationCode?> GetAuthorizationCodeAsync(string code);

        /// <summary>
        /// 認可コードを使用済みにマークする（Compare-And-Set）。
        /// 「未使用かつ未期限切れ」の行だけをアトミックに更新し、更新できたときのみ true を返す。
        /// false のときは未存在・使用済み・期限切れ・並行交換に負けた のいずれかで、呼び出し側は
        /// トークンを発行してはならない。
        /// </summary>
        Task<bool> MarkAsUsedAsync(string code);

        /// <summary>
        /// 期限切れの認可コードをクリーンアップする
        /// </summary>
        Task<int> CleanupExpiredCodesAsync();

        /// <summary>
        /// 統計情報を取得する
        /// </summary>
        Task<AuthorizationCodeStatistics> GetStatisticsAsync();
    }

    /// <summary>
    /// 認可コード統計情報
    /// </summary>
    public class AuthorizationCodeStatistics
    {
        public int TotalCodes { get; set; }
        public int ActiveCodes { get; set; }
        public int ExpiredCodes { get; set; }
        public int UsedCodes { get; set; }
    }
}