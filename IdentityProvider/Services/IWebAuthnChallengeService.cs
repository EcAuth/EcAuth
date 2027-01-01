using IdentityProvider.Models;

namespace IdentityProvider.Services
{
    /// <summary>
    /// WebAuthnチャレンジ管理サービスのインターフェース
    /// </summary>
    public interface IWebAuthnChallengeService
    {
        /// <summary>
        /// チャレンジ生成リクエスト
        /// </summary>
        public class ChallengeRequest
        {
            /// <summary>
            /// チャレンジタイプ（"registration" または "authentication"）
            /// </summary>
            public string Type { get; set; } = string.Empty;

            /// <summary>
            /// ユーザータイプ（"b2b" または "b2c"）
            /// </summary>
            public string UserType { get; set; } = string.Empty;

            /// <summary>
            /// ユーザーSubject（B2B 登録と B2C 登録では必須、認証では null 許容）
            /// </summary>
            public string? Subject { get; set; }

            /// <summary>
            /// Relying Party ID（EC-CUBEサイトのドメイン）
            /// </summary>
            public string? RpId { get; set; }

            /// <summary>
            /// クライアントID
            /// </summary>
            public int ClientId { get; set; }

            /// <summary>
            /// このセッションで発行する allowCredentials の credential_id（Base64URL 形式）。
            /// WebAuthn Level 3 §7.2 Step 5 の照合のためチャレンジへ束縛する。
            /// null は「記録しない」を意味する（登録チャレンジなど Step 5 が適用されない経路）。
            /// 空リストは「allowCredentials を空で発行した」ことの記録で、Step 5 は適用されない。
            /// </summary>
            public IReadOnlyList<string>? AllowedCredentialIds { get; set; }

            /// <summary>
            /// B2C の登録で、register/verify まで保存する会員の情報。B2C の登録では必須で、それ以外では指定できない。
            /// </summary>
            public B2CRegistrationContext? RegistrationContext { get; set; }
        }

        /// <summary>
        /// チャレンジ生成結果
        /// </summary>
        public class ChallengeResult
        {
            /// <summary>
            /// セッションID（ユニーク識別子）
            /// </summary>
            public string SessionId { get; set; } = string.Empty;

            /// <summary>
            /// チャレンジ（Base64URL形式、32バイト以上）
            /// </summary>
            public string Challenge { get; set; } = string.Empty;

            /// <summary>
            /// 有効期限（5分後）
            /// </summary>
            public DateTimeOffset ExpiresAt { get; set; }
        }

        /// <summary>
        /// チャレンジを生成する（32バイトランダム、5分有効）
        /// </summary>
        /// <param name="request">チャレンジ生成リクエスト</param>
        /// <returns>チャレンジ生成結果</returns>
        Task<ChallengeResult> GenerateChallengeAsync(ChallengeRequest request);

        /// <summary>
        /// セッションIDでチャレンジを取得する
        /// </summary>
        /// <param name="sessionId">セッションID</param>
        /// <returns>チャレンジ（期限切れまたは存在しない場合はnull）</returns>
        Task<WebAuthnChallenge?> GetChallengeBySessionIdAsync(string sessionId);

        /// <summary>
        /// チャレンジを使用済みとして削除する
        /// </summary>
        /// <param name="sessionId">セッションID</param>
        /// <returns>削除に成功した場合true</returns>
        Task<bool> ConsumeChallengeAsync(string sessionId);

        /// <summary>
        /// チャレンジを取り出して消費する（EcAuth#602）。検証より先に呼び、結果にかかわらず 1 回で使い切る。
        /// 同じ session_id の要求が同時に来ても、チャレンジを受け取れるのは 1 つだけ。
        /// </summary>
        /// <param name="sessionId">セッション ID</param>
        /// <param name="userType">"b2b" または "b2c"。違う種別のチャレンジは消費しない</param>
        /// <param name="type">"registration" または "authentication"。違う種別のチャレンジは消費しない</param>
        /// <returns>チャレンジ。無い、期限切れ、種別違い、別の要求が先に消費した場合は null</returns>
        Task<WebAuthnChallenge?> TakeChallengeAsync(string sessionId, string userType, string type);

        /// <summary>
        /// 期限切れチャレンジをクリーンアップする
        /// </summary>
        /// <returns>削除された件数</returns>
        Task<int> CleanupExpiredChallengesAsync();
    }
}
