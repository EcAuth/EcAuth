namespace IdentityProvider.Exceptions
{
    /// <summary>
    /// B2C パスキー API の要求を受け付けられない（EcAuth#602）。コントローラーが <c>error</c> /
    /// <c>error_description</c> の応答に変換する。<see cref="Exception.Message"/> は応答に出るので、
    /// 内部の詳細は入れずログに残す。
    /// </summary>
    public class B2CPasskeyException : Exception
    {
        public string Error { get; }
        public int StatusCode { get; }

        public B2CPasskeyException(string error, string message, int statusCode = StatusCodes.Status400BadRequest)
            : base(message)
        {
            Error = error;
            StatusCode = statusCode;
        }
    }
}
