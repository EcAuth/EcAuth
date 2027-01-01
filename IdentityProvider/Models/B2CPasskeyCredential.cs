using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;

namespace IdentityProvider.Models
{
    /// <summary>
    /// B2C ユーザー（<see cref="EcAuthUser"/>）のパスキー（EcAuth#602）。
    ///
    /// B2B の <see cref="B2BPasskeyCredential"/> とテーブルを分ける。同じ EC サイトでは管理画面とフロントの
    /// RP ID が一致し、ブラウザは管理者のパスキーも候補に出すため、管理者のクレデンシャルが
    /// 顧客のログインで見つからないことをテーブルの分離で保証する。
    /// </summary>
    [Table("b2c_passkey_credential")]
    public class B2CPasskeyCredential
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        [Column("id")]
        public int Id { get; set; }

        /// <summary>所有者の <see cref="EcAuthUser.Subject"/>。ユーザーを削除すると一緒に消える。</summary>
        [Column("ecauth_subject")]
        [MaxLength(255)]
        [Required]
        public string EcAuthSubject { get; set; } = string.Empty;

        [Column("credential_id")]
        [Required]
        public byte[] CredentialId { get; set; } = Array.Empty<byte>();

        [Column("public_key")]
        [Required]
        public byte[] PublicKey { get; set; } = Array.Empty<byte>();

        [Column("sign_count")]
        [Required]
        public uint SignCount { get; set; } = 0;

        [Column("device_name")]
        [MaxLength(255)]
        public string? DeviceName { get; set; }

        [Column("aa_guid")]
        [Required]
        public Guid AaGuid { get; set; } = Guid.Empty;

        [Column("transports")]
        [MaxLength(500)]
        public string? TransportsJson { get; set; }

        [NotMapped]
        public string[] Transports
        {
            get => string.IsNullOrEmpty(TransportsJson)
                ? Array.Empty<string>()
                : JsonSerializer.Deserialize<string[]>(TransportsJson) ?? Array.Empty<string>();
            set => TransportsJson = value == null || value.Length == 0
                ? null
                : JsonSerializer.Serialize(value);
        }

        /// <summary>
        /// 登録時の <c>clientExtensionResults.credProps.rk</c>。discoverable credential かどうか。
        /// ブラウザが返さなかったときは null（不明）。
        /// </summary>
        [Column("resident_key")]
        public bool? ResidentKey { get; set; }

        /// <summary>
        /// 登録した Client。認証時に、ログイン先の Client と一致することを必ず検証する
        /// （同じドメインに複数の B2C Client があっても取り違えない）。
        /// </summary>
        [Column("client_id")]
        [Required]
        public int ClientId { get; set; }

        [Column("created_at")]
        public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

        [Column("last_used_at")]
        public DateTimeOffset? LastUsedAt { get; set; }

        public EcAuthUser? EcAuthUser { get; set; }
        public Client? Client { get; set; }
    }
}
