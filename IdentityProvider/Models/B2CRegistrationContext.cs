namespace IdentityProvider.Models
{
    /// <summary>
    /// B2C パスキーの register/options で受け取った会員の情報（EcAuth#602）。
    /// ユーザーは register/verify で作るため、それまでの間 <see cref="WebAuthnChallenge"/> に保存する。
    /// verify で再送させないのは、options と違う会員にパスキーが紐付くのを防ぐため。
    /// 平文のメールアドレスや customer_id は持たない。
    /// </summary>
    /// <param name="ExternalId"><c>customer:{customer_id}</c> のハッシュ（<see cref="EcAuthUserIdentity.ExternalId"/>）。</param>
    /// <param name="EmailHash">メールアドレスのハッシュ。無いときは空文字列（<see cref="EcAuthUser.EmailHash"/>）。</param>
    /// <param name="EmailVerified">EC-CUBE がメールアドレスを確認済みか。</param>
    public sealed record B2CRegistrationContext(string ExternalId, string EmailHash, bool EmailVerified);
}
