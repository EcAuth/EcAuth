using System.Text.Json;
using IdentityProvider.Models;
using IdentityProvider.Services;
using Xunit;

namespace IdentityProvider.Test.Services
{
    /// <summary>IdP ごとの normalizer の選択と、userinfo の読み方を検証する（EcAuth#62）。</summary>
    public class ExternalUserNormalizersTests
    {
        private static ExternalUserInfo Normalize(IExternalUserNormalizer normalizer, string json)
        {
            using var doc = JsonDocument.Parse(json);
            return normalizer.Normalize(doc.RootElement);
        }

        // ---- 選択 ----

        [Theory]
        [InlineData(null, null, typeof(OidcUserNormalizer))]
        [InlineData(null, "custom", typeof(OidcUserNormalizer))]
        [InlineData("google", "google", typeof(GoogleUserNormalizer))]
        [InlineData("line", "line:1234567890", typeof(LineUserNormalizer))]
        [InlineData("yahoojp", "yahoojp:dev-1", typeof(YahooJapanUserNormalizer))]
        public void Find_ReturnsNormalizerForType(string? type, string? subjectNamespace, Type expected)
        {
            var normalizer = ExternalUserNormalizers.Find(new OpenIdProvider { ProviderType = type, SubjectNamespace = subjectNamespace });

            Assert.IsType(expected, normalizer);
        }

        [Theory]
        [InlineData("unknown", null)]
        [InlineData("Google", "google")]
        [InlineData("", null)]
        [InlineData("google", null)]
        [InlineData("google", "google:1")]
        [InlineData("line", null)]
        [InlineData("line", "line:")]
        [InlineData("line", "line: ")]
        [InlineData("line", "google")]
        [InlineData("yahoojp", null)]
        [InlineData("yahoojp", "yahoojp:")]
        // 種類の設定漏れ。OIDC 標準の緩い確認条件を使わせない
        [InlineData(null, "google")]
        [InlineData(null, "Google ")]
        [InlineData(null, "line:123")]
        [InlineData(null, "yahoojp:dev-1")]
        public void Find_WithMisconfiguredRow_ReturnsNull(string? type, string? subjectNamespace)
        {
            Assert.Null(ExternalUserNormalizers.Find(new OpenIdProvider { ProviderType = type, SubjectNamespace = subjectNamespace }));
        }

        // ---- OIDC 標準 ----

        [Theory]
        [InlineData("true", true)]
        [InlineData("\"true\"", true)]
        [InlineData("false", false)]
        [InlineData("\"false\"", false)]
        [InlineData("\"yes\"", false)]
        [InlineData("1", false)]
        [InlineData("null", false)]
        public void Oidc_ReadsEmailVerified(string value, bool expected)
        {
            var info = Normalize(new OidcUserNormalizer(), $"{{\"sub\":\"s1\",\"email\":\"user@example.com\",\"email_verified\":{value}}}");

            Assert.Equal("s1", info.Subject);
            Assert.Equal("user@example.com", info.Email);
            Assert.Equal(expected, info.EmailVerified);
        }

        [Theory]
        [InlineData("{\"sub\":\"s1\",\"email_verified\":true}")]
        [InlineData("{\"sub\":\"s1\",\"email\":null,\"email_verified\":true}")]
        [InlineData("{\"sub\":\"s1\",\"email\":\"\",\"email_verified\":true}")]
        public void Oidc_WithoutEmail_IsNotVerified(string json)
        {
            var info = Normalize(new OidcUserNormalizer(), json);

            Assert.True(string.IsNullOrEmpty(info.Email));
            Assert.False(info.EmailVerified);
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("{\"sub\":null}")]
        [InlineData("{\"sub\":\"\"}")]
        [InlineData("{\"sub\":{}}")]
        [InlineData("[]")]
        [InlineData("null")]
        public void Oidc_WithoutSubject_Throws(string json)
        {
            Assert.Throws<InvalidOperationException>(() => Normalize(new OidcUserNormalizer(), json));
        }

        // ---- Google ----

        [Theory]
        [InlineData("user@gmail.com", null, "true", true)]
        [InlineData("User@Gmail.com", null, "\"true\"", true)]
        [InlineData("user@example.com", "example.com", "true", true)]
        // Google が管理していないメールアドレスは、確認後に所有者が変わっていても true のままになりうる
        [InlineData("user@example.com", null, "true", false)]
        [InlineData("user@example.com", "", "true", false)]
        [InlineData("user@gmail.com.example.com", null, "true", false)]
        [InlineData("user@notgmail.com", null, "true", false)]
        [InlineData("user@gmail.com", null, "false", false)]
        [InlineData("user@example.com", "example.com", "false", false)]
        public void Google_TreatsEmailAsVerifiedOnlyWhenGoogleIsAuthoritative(string email, string? hd, string verified, bool expected)
        {
            var hdJson = hd == null ? "" : $",\"hd\":\"{hd}\"";
            var info = Normalize(new GoogleUserNormalizer(), $"{{\"sub\":\"g1\",\"email\":\"{email}\",\"email_verified\":{verified}{hdJson}}}");

            Assert.Equal("g1", info.Subject);
            Assert.Equal(email, info.Email);
            Assert.Equal(expected, info.EmailVerified);
        }

        // ---- LINE ----

        [Fact]
        public void Line_ReadsSubAndIgnoresEmail()
        {
            var info = Normalize(new LineUserNormalizer(),
                "{\"sub\":\"U1\",\"name\":\"n\",\"picture\":\"p\",\"email\":\"user@example.com\",\"email_verified\":true}");

            Assert.Equal("U1", info.Subject);
            Assert.Null(info.Email);
            Assert.False(info.EmailVerified);
        }

        [Fact]
        public void Line_WithProfileApiResponse_Throws()
        {
            // /v2/profile の形（userId）は OIDC の userinfo ではないので受け付けない
            Assert.Throws<InvalidOperationException>(() => Normalize(new LineUserNormalizer(), "{\"userId\":\"U1\",\"displayName\":\"n\"}"));
        }

        // ---- Yahoo! JAPAN ID ----

        [Fact]
        public void YahooJapan_ReadsStringEmailVerified()
        {
            var info = Normalize(new YahooJapanUserNormalizer(),
                "{\"sub\":\"Y1\",\"email\":\"user@example.com\",\"email_verified\":\"true\"}");

            Assert.Equal("Y1", info.Subject);
            Assert.True(info.EmailVerified);
        }

        // ---- スコープ ----

        [Fact]
        public void DefaultScopes_PerProvider()
        {
            Assert.Equal("openid email profile", new OidcUserNormalizer().DefaultScopes);
            Assert.Equal("openid email profile", new GoogleUserNormalizer().DefaultScopes);
            Assert.Equal("openid email profile", new YahooJapanUserNormalizer().DefaultScopes);
            Assert.Equal("openid profile", new LineUserNormalizer().DefaultScopes);
        }
    }
}
