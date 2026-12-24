using IdentityProvider.Models;

namespace IdentityProvider.Services
{
    /// <summary>
    /// EC-CUBE の会員に紐づくデータの管理（EcAuth#602）。呼び出し元が Client を認証してから呼ぶ。
    /// 会員は識別子（customer_id）だけで特定し、メールアドレスでは探さない。
    /// </summary>
    public interface IB2CMemberService
    {
        /// <returns>会員の subject とパスキー。パスキーを使ったことが無い会員は subject が null。</returns>
        Task<(string? Subject, IReadOnlyList<B2CPasskeyCredential> Passkeys)> GetPasskeysAsync(Client client, string customerId);

        /// <returns>削除したら true。無いか、その会員のものでなければ false。</returns>
        Task<bool> DeletePasskeyAsync(Client client, string customerId, string credentialId);

        /// <summary>
        /// メールアドレスの変更を反映する。変わったら未確認にする（EC-CUBE は変更後のアドレスを確認しないため）。
        /// 対象がいなくても成功とする。
        /// </summary>
        Task ChangeEmailAsync(Client client, string customerId, string email);

        /// <summary>
        /// 退会した会員のデータを物理削除する。<c>monthly_active_user</c> は請求の根拠なので残す。
        /// プラグインが失敗時に再送するので、対象がいなくても成功とする。
        /// </summary>
        Task DeleteMemberAsync(Client client, string customerId);
    }
}
