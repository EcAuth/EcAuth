using IdentityProvider.Models;
using Microsoft.EntityFrameworkCore;

namespace IdentityProvider.Services
{
    /// <summary>
    /// 使われずに残った B2C の WebAuthn チャレンジを定期的に削除する（EcAuth#602）。
    ///
    /// B2C の authenticate/options は認証なしで呼べ、呼ばれるたびに 1 行増える。
    /// B2B の行は削除しない。残った行を、導入が止まっている店舗を見つける手がかりとして
    /// 運用で使っているため（中断した登録・認証の痕跡になる）。
    /// </summary>
    public class WebAuthnChallengeCleanupService : BackgroundService
    {
        private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

        /// <summary>期限が切れてから削除するまでの猶予。障害の調査で直近の行を見られるようにする。</summary>
        public static readonly TimeSpan Retention = TimeSpan.FromDays(1);

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<WebAuthnChallengeCleanupService> _logger;

        public WebAuthnChallengeCleanupService(
            IServiceScopeFactory scopeFactory, ILogger<WebAuthnChallengeCleanupService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(Interval);
            try
            {
                do
                {
                    try
                    {
                        await using var scope = _scopeFactory.CreateAsyncScope();
                        var context = scope.ServiceProvider.GetRequiredService<EcAuthDbContext>();
                        var deleted = await SelectTargets(context, DateTimeOffset.UtcNow).ExecuteDeleteAsync(stoppingToken);
                        if (deleted > 0)
                        {
                            _logger.LogInformation("期限切れの B2C チャレンジを {Count} 件削除しました。", deleted);
                        }
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        // 失敗してもサービスは続ける（次回の実行で再試行）。
                        _logger.LogError(ex, "期限切れの B2C チャレンジの削除に失敗しました。");
                    }
                }
                while (await timer.WaitForNextTickAsync(stoppingToken));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // シャットダウンに伴うキャンセルは正常終了として扱う。
            }
        }

        /// <summary>削除の対象。</summary>
        /// <remarks>バックグラウンド処理にはテナントが無いので、クエリフィルターを外して全テナント分を消す。</remarks>
        public static IQueryable<WebAuthnChallenge> SelectTargets(EcAuthDbContext context, DateTimeOffset now)
        {
            var cutoff = now - Retention;
            return context.WebAuthnChallenges
                .IgnoreQueryFilters()
                .Where(c => c.UserType == "b2c" && c.ExpiresAt < cutoff);
        }
    }
}
