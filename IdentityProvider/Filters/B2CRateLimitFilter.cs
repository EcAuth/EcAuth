using IdentityProvider.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace IdentityProvider.Filters
{
    /// <summary>client_id を本文に持つ B2C API の要求。</summary>
    public interface IB2CClientRequest
    {
        string ClientId { get; }
    }

    /// <summary>
    /// <see cref="B2CRateLimiter"/> を適用する。client_id が本文にあるので、ミドルウェアではなく
    /// モデルバインドの後に動くアクションフィルターにする。
    /// </summary>
    public sealed class B2CRateLimitFilter : IActionFilter
    {
        /// <summary>実在する client_id はこの長さに収まる。任意の長い文字列をキーとして溜めさせない。</summary>
        private const int MaxClientIdLength = 512;

        private readonly B2CRateLimiter _limiter;
        private readonly ILogger<B2CRateLimitFilter> _logger;

        public B2CRateLimitFilter(B2CRateLimiter limiter, ILogger<B2CRateLimitFilter> logger)
        {
            _limiter = limiter;
            _logger = logger;
        }

        public void OnActionExecuting(ActionExecutingContext context)
        {
            var clientId = context.ActionArguments.Values.OfType<IB2CClientRequest>().FirstOrDefault()?.ClientId ?? "";
            if (clientId.Length > MaxClientIdLength)
            {
                clientId = "(too long)";
            }
            var ip = context.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (_limiter.TryAcquire(clientId, ip))
            {
                return;
            }

            _logger.LogWarning("B2CRateLimit.Exceeded: clientId={ClientId} ip={Ip} enforced={Enforced}",
                clientId, ip, _limiter.Options.Enforce);
            if (!_limiter.Options.Enforce)
            {
                return;
            }

            context.HttpContext.Response.Headers.RetryAfter = _limiter.Options.WindowSeconds.ToString();
            context.Result = new ObjectResult(new
            {
                error = "rate_limit_exceeded",
                error_description = "リクエストが多すぎます。しばらく待ってからやり直してください。"
            })
            { StatusCode = StatusCodes.Status429TooManyRequests };
        }

        public void OnActionExecuted(ActionExecutedContext context)
        {
        }
    }
}
