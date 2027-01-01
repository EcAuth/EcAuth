using System.Text.Json.Serialization;
using Asp.Versioning;
using IdentityProvider.Filters;
using IdentityProvider.Models;
using IdentityProvider.Services;
using IdpUtilities.Security;
using Microsoft.AspNetCore.Mvc;

namespace IdentityProvider.Controllers
{
    /// <summary>EC-CUBE の会員の変更を EcAuth に反映する API（EcAuth#602）。</summary>
    [Route("v{version:apiVersion}/b2c/users")]
    [ApiVersion("1.0")]
    public class B2CUserController : B2CControllerBase
    {
        private readonly IB2CMemberService _memberService;

        public B2CUserController(
            IB2CMemberService memberService,
            EcAuthDbContext context,
            ISecretProtector secretProtector,
            ILogger<B2CUserController> logger)
            : base(context, secretProtector, logger)
        {
            _memberService = memberService;
        }

        public class MemberRequest : IB2CClientRequest
        {
            [JsonPropertyName("client_id")]
            public string ClientId { get; set; } = string.Empty;
            [JsonPropertyName("client_secret")]
            public string ClientSecret { get; set; } = string.Empty;
            /// <summary>EC-CUBE の会員 ID。</summary>
            [JsonPropertyName("customer_id")]
            public string CustomerId { get; set; } = string.Empty;
        }

        public class ChangeEmailRequest : MemberRequest
        {
            [JsonPropertyName("email")]
            public string Email { get; set; } = string.Empty;
        }

        /// <summary>メールアドレスの変更を反映する。変更後は未確認として扱う。</summary>
        [HttpPost("email")]
        public Task<IActionResult> ChangeEmail([FromBody] ChangeEmailRequest request) => HandleAsync(async () =>
        {
            var client = await AuthenticateClientAsync(request.ClientId, request.ClientSecret);
            await _memberService.ChangeEmailAsync(client, request.CustomerId, request.Email);
            return Ok(new { success = true });
        });

        /// <summary>退会した会員のデータを消す。何度呼んでも成功する。</summary>
        [HttpPost("delete")]
        public Task<IActionResult> Delete([FromBody] MemberRequest request) => HandleAsync(async () =>
        {
            var client = await AuthenticateClientAsync(request.ClientId, request.ClientSecret);
            await _memberService.DeleteMemberAsync(client, request.CustomerId);
            return Ok(new { success = true });
        });
    }
}
