using System.Security.Cryptography;
using IdentityProvider.Models;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace IdentityProvider.Services
{
    public class AuthorizationCodeService : IAuthorizationCodeService
    {
        private readonly EcAuthDbContext _context;
        private readonly ILogger<AuthorizationCodeService> _logger;

        public AuthorizationCodeService(EcAuthDbContext context, ILogger<AuthorizationCodeService> logger)
        {
            _context = context;
            _logger = logger;
        }

        /// <summary>
        /// セキュアなコード生成（32バイトのランダム値をBase64URL形式で）
        /// </summary>
        private string GenerateSecureCode()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            return Base64UrlTextEncoder.Encode(bytes);
        }

        /// <summary>
        /// コードが既に存在するかチェック
        /// </summary>
        private async Task<bool> CodeExistsAsync(string code)
        {
            return await _context.AuthorizationCodes
                .AnyAsync(ac => ac.Code == code);
        }

        /// <summary>
        /// リクエストパラメータの検証
        /// </summary>
        private void ValidateRequest(IAuthorizationCodeService.AuthorizationCodeRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.Subject))
                throw new ArgumentException("Subject は必須です", nameof(request.Subject));

            if (request.ClientId <= 0)
                throw new ArgumentException("ClientId は正の値である必要があります", nameof(request.ClientId));

            if (string.IsNullOrWhiteSpace(request.RedirectUri))
                throw new ArgumentException("RedirectUri は必須です", nameof(request.RedirectUri));

            if (!Uri.TryCreate(request.RedirectUri, UriKind.Absolute, out _))
                throw new ArgumentException("RedirectUri は有効なURLである必要があります", nameof(request.RedirectUri));

            if (request.ExpirationMinutes <= 0 || request.ExpirationMinutes > 30)
                throw new ArgumentException("ExpirationMinutes は1分から30分の範囲で指定してください", nameof(request.ExpirationMinutes));

            // PKCE: CodeChallenge を指定する場合の検証
            if (!string.IsNullOrEmpty(request.CodeChallenge))
            {
                // RFC 7636 Section 4.2 の 43*128unreserved。呼び出し側（各コントローラ）でも
                // 検証して 400 を返すが、ここは多層防御。AuthorizationCode.CodeChallenge は
                // MaxLength(128) のため、128 文字超を素通しすると保存時に
                // DbUpdateException（桁溢れ）→ 500 になる。
                if (!Security.PkceValidator.IsValidChallengeFormat(request.CodeChallenge))
                    throw new ArgumentException("code_challenge の形式が不正です", nameof(request.CodeChallenge));

                // method は "S256" のみ許容する
                if (!Security.PkceValidator.IsSupportedMethod(request.CodeChallengeMethod))
                    throw new ArgumentException("code_challenge_method は S256 のみサポートします", nameof(request.CodeChallengeMethod));
            }
        }


        public async Task<AuthorizationCode> GenerateAuthorizationCodeAsync(
            IAuthorizationCodeService.AuthorizationCodeRequest request)
        {
            // パラメータ検証
            ValidateRequest(request);

            // ユニークなコードを生成（衝突チェック付き）
            string code;
            int attempts = 0;
            do
            {
                code = GenerateSecureCode();
                attempts++;
                if (attempts > 5)
                {
                    _logger.LogError("認可コード生成で最大試行回数に達しました");
                    throw new InvalidOperationException("認可コード生成に失敗しました");
                }
            } while (await CodeExistsAsync(code));

            // SubjectType はリクエストで指定された種別をそのまま記録する
            var subjectType = request.SubjectType;

            // 認可コードエンティティ作成
            var authorizationCode = new AuthorizationCode
            {
                Code = code,
                // 統一Subject と SubjectType を設定
                Subject = request.Subject,
                SubjectType = subjectType,
                ClientId = request.ClientId,
                RedirectUri = request.RedirectUri,
                Scope = request.Scope,
                State = request.State,
                CodeChallenge = string.IsNullOrEmpty(request.CodeChallenge) ? null : request.CodeChallenge,
                CodeChallengeMethod = string.IsNullOrEmpty(request.CodeChallenge)
                    ? null
                    : (string.IsNullOrEmpty(request.CodeChallengeMethod) ? "S256" : request.CodeChallengeMethod),
                AuthMethod = request.AuthMethod,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(request.ExpirationMinutes),
                IsUsed = false,
                CreatedAt = DateTimeOffset.UtcNow
            };

            // データベースに保存
            _context.AuthorizationCodes.Add(authorizationCode);
            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "認可コード生成: Subject={Subject}, SubjectType={SubjectType}, ClientId={ClientId}, ExpiresAt={ExpiresAt}",
                request.Subject, subjectType, request.ClientId, authorizationCode.ExpiresAt);

            return authorizationCode;
        }

        public async Task<AuthorizationCode?> GetAuthorizationCodeAsync(string code)
        {
            if (string.IsNullOrWhiteSpace(code))
                return null;

            var authorizationCode = await _context.AuthorizationCodes
                .Include(ac => ac.Client)
                    .ThenInclude(c => c!.Organization)
                .FirstOrDefaultAsync(ac => ac.Code == code);

            if (authorizationCode == null)
            {
                _logger.LogWarning("認可コードが見つかりません: Code={Code}", code);
                return null;
            }

            // 期限切れチェック
            if (authorizationCode.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                _logger.LogWarning(
                    "期限切れの認可コードが要求されました: Code={Code}, ExpiresAt={ExpiresAt}",
                    code, authorizationCode.ExpiresAt);
                return null;
            }

            // 既に使用済みかチェック
            if (authorizationCode.IsUsed)
            {
                _logger.LogWarning(
                    "使用済みの認可コードが要求されました: Code={Code}, UsedAt={UsedAt}",
                    code, authorizationCode.UsedAt);
                return null;
            }

            return authorizationCode;
        }

        public async Task<bool> MarkAsUsedAsync(string code)
        {
            if (string.IsNullOrWhiteSpace(code))
                return false;

            var now = DateTimeOffset.UtcNow;
            var affected = await TryMarkAsUsedAsync(code, now);

            if (affected == 0)
            {
                // 見つからない / 使用済み / 期限切れ のいずれか。どれかは区別しない
                // （並行交換に負けた場合も「使用済み」としてここに落ちる）。
                _logger.LogWarning("認可コードを使用済みにできませんでした（未存在・使用済み・期限切れ）: Code={Code}", code);
                return false;
            }

            _logger.LogInformation(
                "認可コードを使用済みにマークしました: Code={Code}, UsedAt={UsedAt}",
                code, now);

            return true;
        }

        /// <summary>
        /// 認可コードの使用済みマーキングの Compare-And-Set（EcAuth#461）。
        /// <para>
        /// 「未使用かつ未期限切れ」の行だけを対象にしたアトミック UPDATE で、影響行数 1 のときだけ
        /// 成功とする。read-then-write（IsUsed を読んでから SaveChanges）だと、並行するトークン交換が
        /// 両方チェックを通過して同一コードを二重交換できる余地があるため。
        /// </para>
        /// <para>
        /// 原子性は実 DB（統合テスト / E2E）で担保する。<c>ExecuteUpdate</c> は EF Core の InMemory
        /// プロバイダー非対応のため、ユニットテストではこのメソッドを override して逐次の単発契約のみ検証する
        /// （<c>MagicLinkService.TryConsumeTokenAsync</c> と同じ流儀）。
        /// </para>
        /// </summary>
        protected virtual Task<int> TryMarkAsUsedAsync(string code, DateTimeOffset now)
        {
            return _context.AuthorizationCodes
                .Where(ac => ac.Code == code && !ac.IsUsed && ac.ExpiresAt > now)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(ac => ac.IsUsed, true)
                    .SetProperty(ac => ac.UsedAt, now));
        }

        public async Task<int> CleanupExpiredCodesAsync()
        {
            var expiredCodes = await _context.AuthorizationCodes
                .Include(ac => ac.Client)
                    .ThenInclude(c => c!.Organization)
                .Where(ac => ac.ExpiresAt <= DateTimeOffset.UtcNow)
                .ToListAsync();

            if (expiredCodes.Count == 0)
            {
                _logger.LogInformation("クリーンアップ対象の期限切れ認可コードはありません");
                return 0;
            }

            _context.AuthorizationCodes.RemoveRange(expiredCodes);
            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "期限切れ認可コードをクリーンアップしました: Count={Count}",
                expiredCodes.Count);

            return expiredCodes.Count;
        }

        public async Task<AuthorizationCodeStatistics> GetStatisticsAsync()
        {
            var now = DateTimeOffset.UtcNow;

            var totalCodes = await _context.AuthorizationCodes.CountAsync();
            var activeCodes = await _context.AuthorizationCodes
                .Where(ac => !ac.IsUsed && ac.ExpiresAt > now)
                .CountAsync();
            var expiredCodes = await _context.AuthorizationCodes
                .Where(ac => ac.ExpiresAt <= now)
                .CountAsync();
            var usedCodes = await _context.AuthorizationCodes
                .Where(ac => ac.IsUsed)
                .CountAsync();

            return new AuthorizationCodeStatistics
            {
                TotalCodes = totalCodes,
                ActiveCodes = activeCodes,
                ExpiredCodes = expiredCodes,
                UsedCodes = usedCodes
            };
        }
    }
}