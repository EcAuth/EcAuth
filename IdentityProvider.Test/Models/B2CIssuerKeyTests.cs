using IdentityProvider.Models;
using Xunit;

namespace IdentityProvider.Test.Models
{
    public class B2CIssuerKeyTests
    {
        private static OpenIdProvider Provider(int id, string? subjectNamespace) => new()
        {
            Id = id,
            Name = "p",
            IdpClientId = "x",
            IdpClientSecret = "y",
            SubjectNamespace = subjectNamespace
        };

        [Theory]
        [InlineData("google", "idp:client-a:google")]
        [InlineData("line:1234567890", "idp:client-a:line:1234567890")]
        [InlineData(null, "idp:client-a:row:7")]
        [InlineData("", "idp:client-a:row:7")]
        [InlineData("  ", "idp:client-a:row:7")]
        public void ForIdp_CombinesClientAndSubjectNamespace(string? subjectNamespace, string expected)
        {
            Assert.Equal(expected, B2CIssuerKey.ForIdp("client-a", Provider(7, subjectNamespace)));
        }

        [Fact]
        public void ForIdp_UnsavedProviderWithoutNamespace_IsRejected()
        {
            // id が 0 のままだと、未保存の行がすべて同じ issuer_key になる
            Assert.Throws<ArgumentException>(() => B2CIssuerKey.ForIdp("client-a", Provider(0, null)));
        }

        [Theory]
        [InlineData("")]
        [InlineData(" ")]
        public void ForIdp_EmptyClientId_IsRejected(string clientId)
        {
            Assert.Throws<ArgumentException>(() => B2CIssuerKey.ForIdp(clientId, Provider(7, "google")));
        }

        [Fact]
        public void ForIdp_LongestComponents_FitInColumn()
        {
            var key = B2CIssuerKey.ForIdp(new string('c', 512), Provider(7, new string('n', OpenIdProvider.SubjectNamespaceMaxLength)));

            Assert.Equal(EcAuthUserIdentity.IssuerKeyMaxLength, key.Length);
        }
    }
}
