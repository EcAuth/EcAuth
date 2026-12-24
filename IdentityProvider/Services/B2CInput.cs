using IdentityProvider.Exceptions;

namespace IdentityProvider.Services
{
    /// <summary>B2C API の入力の検証（EcAuth#602）。</summary>
    internal static class B2CInput
    {
        private const int MaxTextLength = 255;

        /// <summary>前後の空白を除いた値を返す。空か長すぎるときは invalid_request。</summary>
        public static string RequireText(string? value, string name)
        {
            var trimmed = value?.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                throw new B2CPasskeyException("invalid_request", $"{name} は必須です。");
            }
            if (trimmed.Length > MaxTextLength)
            {
                throw new B2CPasskeyException("invalid_request", $"{name} は {MaxTextLength} 文字以内で指定してください。");
            }
            return trimmed;
        }

        /// <summary>
        /// EC-CUBE の会員 ID から identity の external_id を作る。接頭辞は EcAuth が付ける
        /// （呼び出し元に付けさせると、付け忘れで別の識別子になる）。
        /// </summary>
        public static string CustomerExternalId(string? customerId) =>
            ExternalIdHasher.Hash($"customer:{RequireText(customerId, "customer_id")}");
    }
}
