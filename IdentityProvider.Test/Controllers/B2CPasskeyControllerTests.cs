using System.Net;
using System.Text.Json;
using Fido2NetLib;
using IdentityProvider.Controllers;
using IdentityProvider.Exceptions;
using IdentityProvider.Filters;
using IdentityProvider.Models;
using IdentityProvider.Services;
using IdentityProvider.Test.TestHelpers;
using IdpUtilities.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace IdentityProvider.Test.Controllers
{
    public class B2CPasskeyControllerTests : IDisposable
    {
        private const string RedirectUri = "https://shop.example.com/ecauth/callback?mode=front";
        private const string Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

        private readonly EcAuthDbContext _context = TestDbContextHelper.CreateInMemoryContext();
        private readonly Mock<IB2CPasskeyService> _service = new();
        private readonly Mock<IAuthorizationCodeService> _codes = new();
        private readonly Mock<IB2CMemberService> _members = new();
        private readonly B2CPasskeyController _controller;
        private readonly B2CUserController _userController;

        public B2CPasskeyControllerTests()
        {
            var organization = new Organization { Code = "shop", Name = "Shop", TenantName = "test-tenant" };
            foreach (var type in new[] { SubjectType.B2C, SubjectType.B2B })
            {
                var client = new Client
                {
                    ClientId = type.ToString(), ClientSecret = "secret", AppName = "Shop", SubjectType = type, Organization = organization
                };
                client.RedirectUris.Add(new RedirectUri { Uri = RedirectUri });
                _context.Clients.Add(client);
            }
            _context.SaveChanges();

            var protector = new Mock<ISecretProtector>();
            protector.Setup(p => p.VerifyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string plain, string stored, CancellationToken _) => plain == stored);
            _codes.Setup(c => c.GenerateAuthorizationCodeAsync(It.IsAny<IAuthorizationCodeService.AuthorizationCodeRequest>()))
                .ReturnsAsync(new AuthorizationCode { Code = "abc" });
            _controller = new B2CPasskeyController(_service.Object, _codes.Object, _members.Object, _context, protector.Object,
                new ConfigurationBuilder().Build(), NullLogger<B2CPasskeyController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            _userController = new B2CUserController(_members.Object, _context, protector.Object, NullLogger<B2CUserController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
        }

        public void Dispose() => _context.Dispose();

        private static (int? Status, JsonElement Body) Read(IActionResult result)
        {
            var o = Assert.IsAssignableFrom<ObjectResult>(result);
            return (o.StatusCode, JsonSerializer.SerializeToElement(o.Value));
        }

        private static B2CPasskeyController.AuthenticateVerifyRequest VerifyRequest() => new()
        {
            ClientId = "B2C", SessionId = "s", RedirectUri = RedirectUri, State = "a b",
            CodeChallenge = Challenge, CodeChallengeMethod = "S256",
            Response = new AuthenticatorAssertionRawResponse { RawId = [1] }
        };

        [Fact]
        public async Task AuthenticateVerify_IssuesCodeCountedAsB2CPasskey()
        {
            _service.Setup(s => s.VerifyAuthenticationAsync(It.IsAny<Client>(), "s", It.IsAny<AuthenticatorAssertionRawResponse>()))
                .ReturnsAsync("subject");

            var (status, body) = Read(await _controller.AuthenticateVerify(VerifyRequest()));

            Assert.Equal(200, status);
            Assert.Equal(RedirectUri + "&code=abc&state=a%20b", body.GetProperty("redirect_url").GetString());
            _codes.Verify(c => c.GenerateAuthorizationCodeAsync(It.Is<IAuthorizationCodeService.AuthorizationCodeRequest>(r =>
                r.Subject == "subject" && r.SubjectType == SubjectType.B2C && r.AuthMethod == "b2c_passkey"
                && r.CodeChallenge == Challenge)));
        }

        public static TheoryData<Action<B2CPasskeyController.AuthenticateVerifyRequest>> InvalidVerifyRequests => new()
        {
            r => r.SessionId = "",
            r => r.Response = null!,
            r => r.RedirectUri = "https://evil.example.com/",
            r => r.State = new string('a', 501),
            r => r.CodeChallenge = null,
            r => r.CodeChallenge = "short",
            r => r.CodeChallengeMethod = "plain",
            r => r.ClientId = "B2B",
        };

        [Theory]
        [MemberData(nameof(InvalidVerifyRequests))]
        public async Task AuthenticateVerify_InvalidInput_IsRejectedBeforeConsumingChallenge(
            Action<B2CPasskeyController.AuthenticateVerifyRequest> change)
        {
            var request = VerifyRequest();
            change(request);

            var (status, body) = Read(await _controller.AuthenticateVerify(request));

            Assert.Equal((400, "invalid_request"), (status, body.GetProperty("error").GetString()));
            _service.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData("B2C", "wrong", 401, "invalid_client")]
        [InlineData("B2C", "", 401, "invalid_client")]
        [InlineData("missing", "secret", 401, "invalid_client")]
        [InlineData("B2B", "secret", 400, "invalid_request")]
        public async Task ServerApis_RequireB2CClientSecret(string clientId, string secret, int expected, string error)
        {
            foreach (var result in new[]
            {
                await _controller.RegisterOptions(new() { ClientId = clientId, ClientSecret = secret }),
                await _controller.RegisterVerify(new() { ClientId = clientId, ClientSecret = secret }),
                await _controller.List(new() { ClientId = clientId, ClientSecret = secret }),
                await _controller.Delete(new() { ClientId = clientId, ClientSecret = secret }),
                await _userController.ChangeEmail(new() { ClientId = clientId, ClientSecret = secret }),
                await _userController.Delete(new() { ClientId = clientId, ClientSecret = secret })
            })
            {
                var (status, body) = Read(result);
                Assert.Equal((expected, error), (status, body.GetProperty("error").GetString()));
            }
            _service.VerifyNoOtherCalls();
            _members.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task Delete_PasskeyOfNoOne_ReturnsNotFound()
        {
            var (status, body) = Read(await _controller.Delete(new() { ClientId = "B2C", ClientSecret = "secret", CustomerId = "1", CredentialId = "AQ" }));
            Assert.Equal((404, "not_found"), (status, body.GetProperty("error").GetString()));
        }

        [Fact]
        public async Task ServiceErrors_AreMappedToResponse_AndUnexpectedOnesAreHidden()
        {
            _service.SetupSequence(s => s.CreateAuthenticationOptionsAsync(It.IsAny<Client>(), It.IsAny<string>()))
                .ThrowsAsync(new B2CPasskeyException("registration_conflict", "x", 409))
                .ThrowsAsync(new InvalidOperationException("内部の詳細"));
            var request = new B2CPasskeyController.AuthenticateOptionsRequest { ClientId = "B2C" };

            Assert.Equal(409, Read(await _controller.AuthenticateOptions(request)).Status);
            var (status, body) = Read(await _controller.AuthenticateOptions(request));
            Assert.Equal(500, status);
            Assert.DoesNotContain("内部の詳細", body.GetRawText());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RateLimit_CountsPerClientAndIp_AndBlocksOnlyWhenEnforced(bool enforce)
        {
            using var limiter = new B2CRateLimiter(Options.Create(new B2CRateLimitOptions { PermitLimit = 2, Enforce = enforce }));
            var filter = new B2CRateLimitFilter(limiter, NullLogger<B2CRateLimitFilter>.Instance);

            IActionResult? Call(string clientId, string ip)
            {
                var http = new DefaultHttpContext();
                http.Connection.RemoteIpAddress = IPAddress.Parse(ip);
                var context = new ActionExecutingContext(
                    new ActionContext(http, new RouteData(), new ActionDescriptor()), [],
                    new Dictionary<string, object?> { ["request"] = new B2CPasskeyController.AuthenticateOptionsRequest { ClientId = clientId } },
                    _controller);
                filter.OnActionExecuting(context);
                return context.Result;
            }

            Assert.Null(Call("a", "192.0.2.1"));
            Assert.Null(Call("a", "192.0.2.1"));
            Assert.Equal(enforce ? 429 : null, (Call("a", "192.0.2.1") as ObjectResult)?.StatusCode);
            Assert.Null(Call("a", "192.0.2.2"));
            Assert.Null(Call("b", "192.0.2.1"));
        }
    }
}
