using System.Text.Json;
using IdentityProvider.Models;

namespace IdentityProvider.Services
{
    /// <summary>
    /// 外部 IdP ごとの差（要求するスコープ、userinfo の読み方、sub の払い出し単位）を吸収する（EcAuth#62）。
    /// 実装は状態を持たない。<see cref="ExternalUserNormalizers"/> が OpenIdProvider の行から選ぶ。
    /// </summary>
    public interface IExternalUserNormalizer
    {
        /// <summary>認可リクエストで要求するスコープ（空白区切り）。</summary>
        string DefaultScopes { get; }

        /// <summary>
        /// <see cref="OpenIdProvider.SubjectNamespace"/> がこの IdP の sub の払い出し単位として正しいか。
        /// </summary>
        bool IsValidSubjectNamespace(string? subjectNamespace);

        /// <summary>userinfo のレスポンスを正規化する。</summary>
        /// <exception cref="InvalidOperationException">userinfo が JSON オブジェクトでない、または sub が無い。</exception>
        ExternalUserInfo Normalize(JsonElement userinfo);
    }
}
