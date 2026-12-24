using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace IdentityProvider.Services
{
    /// <summary>
    /// B2C パスキー API のレート制限（EcAuth#602）。既定値をコードに持つので配線は不要。
    /// 変えるときは <c>B2CRateLimit__Enforce</c> などの環境変数で上書きする。
    /// </summary>
    public sealed class B2CRateLimitOptions
    {
        public const string SectionName = "B2CRateLimit";

        /// <summary>1 つの時間枠で受け付ける回数。実測に基づかない見積もり。</summary>
        public int PermitLimit { get; set; } = 300;
        public int WindowSeconds { get; set; } = 60;

        /// <summary>
        /// 超過を拒否するか。流量が分からないうちは記録だけにして、正常な店舗を止めないようにする。
        /// </summary>
        public bool Enforce { get; set; }
    }

    /// <summary>
    /// client_id と接続元 IP の組ごとに回数を数える。接続元は店舗のサーバーなので IP だけでは
    /// 同居する店舗が巻き込まれ、client_id は公開値なので、それだけでは第三者が使い切れる。
    /// 数はプロセスごとに持つ（複数インスタンスなら、その数だけ上限が緩む）。
    /// </summary>
    public sealed class B2CRateLimiter : IDisposable
    {
        private readonly PartitionedRateLimiter<(string ClientId, string Ip)> _limiter;

        public B2CRateLimiter(IOptions<B2CRateLimitOptions> options)
        {
            Options = options.Value;
            _limiter = PartitionedRateLimiter.Create<(string ClientId, string Ip), (string, string)>(key =>
                RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = Options.PermitLimit,
                    Window = TimeSpan.FromSeconds(Options.WindowSeconds)
                }));
        }

        public B2CRateLimitOptions Options { get; }

        /// <returns>上限の範囲内なら true。</returns>
        public bool TryAcquire(string clientId, string ip)
        {
            using var lease = _limiter.AttemptAcquire((clientId, ip));
            return lease.IsAcquired;
        }

        public void Dispose() => _limiter.Dispose();
    }
}
