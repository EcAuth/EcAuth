using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace IdentityProvider.Models
{
    [Table("open_id_provider")]
    public class OpenIdProvider
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        [Column("id")]
        public int Id { get; set; }
        [Column("name")]
        public string Name { get; set; }
        [Column("idp_client_id")]
        public string IdpClientId { get; set; }
        [Column("idp_client_secret")]
        public string IdpClientSecret { get; set; }
        [Column("discovery_document_uri")]
        public string? DiscoveryDocumentUri { get; set; }
        [Column("issuer")]
        public string? Issuer { get; set; }
        [Column("authorization_endpoint")]
        public string? AuthorizationEndpoint { get; set; }
        [Column("token_endpoint")]
        public string? TokenEndpoint { get; set; }
        [Column("userinfo_endpoint")]
        public string? UserinfoEndpoint { get; set; }
        [Column("jwks_uri")]
        public string? JwksUri { get; set; }
        [Column("created_at")]
        public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
        [Column("updated_at")]
        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        public Client? Client { get; set; }
        [Column("client_id")]
        public int? ClientId { get; set; }

        /// <summary>
        /// IdP の種類（<see cref="ExternalIdpTypes"/>）。スコープと userinfo の読み方を決める（EcAuth#62）。
        /// null は OIDC 標準の IdP として扱う。設定するときは <see cref="SubjectNamespace"/> も
        /// 種類に合う値にする（合わない行ではログインできない）。
        /// </summary>
        [Column("provider_type")]
        [MaxLength(32)]
        [Unicode(false)]
        public string? ProviderType { get; set; }

        /// <summary>subject_namespace の最大長。</summary>
        public const int SubjectNamespaceMaxLength = 128;

        /// <summary>
        /// IdP が sub を払い出す単位（EcAuthDocs#122）。Google は <c>google</c>、LINE は
        /// <c>line:{プロバイダー ID}</c>、Yahoo! JAPAN ID は
        /// <c>yahoojp:{デベロッパー単位の識別子}</c>、Apple は <c>apple:{Team ID}</c>。null はこの行単位
        /// （<c>row:{id}</c>）を意味する。<see cref="B2CIssuerKey.ForIdp"/> が issuer_key に使う。
        ///
        /// 最初のログインより前に決めること。後から変えると issuer_key が変わり、既存ユーザーが
        /// 別人として扱われる（変えるなら ecauth_user_identity の移し替えが要る）。
        /// </summary>
        [Column("subject_namespace")]
        [MaxLength(SubjectNamespaceMaxLength)]
        [Unicode(false)]
        public string? SubjectNamespace { get; set; }

        public ICollection<OpenIdProviderScope> Scopes { get; } = new List<OpenIdProviderScope>();
    }
}
