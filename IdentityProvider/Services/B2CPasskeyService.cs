using System.Text;
using Fido2NetLib;
using Fido2NetLib.Exceptions;
using Fido2NetLib.Objects;
using IdentityProvider.Data;
using IdentityProvider.Exceptions;
using IdentityProvider.Models;
using IdpUtilities;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace IdentityProvider.Services
{
    /// <inheritdoc cref="IB2CPasskeyService"/>
    public class B2CPasskeyService : IB2CPasskeyService
    {
        // App Insights の traces で集計できるよう、B2B（Passkey.Verify.Failed）と同じ形にする。
        private const string VerifyFailedLogTemplate =
            "B2CPasskey.Verify.Failed: clientId={ClientId} sessionId={SessionId} reason={FailureReason}";

        // B2C はパスキーだけでログインが完了するので、端末を持っているだけでは通さない。
        // ブラウザに渡す options と、verify で Fido2 に渡す OriginalOptions の両方に指定する。
        // Fido2.NetLib は OriginalOptions が Required のときだけ UV フラグを確かめる。
        private const UserVerificationRequirement UserVerification = UserVerificationRequirement.Required;

        private readonly EcAuthDbContext _context;
        private readonly IWebAuthnChallengeService _challengeService;
        private readonly IUserService _userService;
        private readonly ILogger<B2CPasskeyService> _logger;
        private readonly Func<Fido2Configuration, IFido2> _fido2Factory;

        public B2CPasskeyService(
            EcAuthDbContext context,
            IWebAuthnChallengeService challengeService,
            IUserService userService,
            ILogger<B2CPasskeyService> logger,
            Func<Fido2Configuration, IFido2>? fido2Factory = null)
        {
            _context = context;
            _challengeService = challengeService;
            _userService = userService;
            _logger = logger;
            _fido2Factory = fido2Factory ?? (config => new Fido2(config));
        }

        public async Task<IB2CPasskeyService.RegistrationOptionsResult> CreateRegistrationOptionsAsync(
            Client client, IB2CPasskeyService.RegistrationOptionsRequest request)
        {
            var rpId = ValidateClientAndRpId(client, request.RpId);
            var email = B2CInput.RequireText(request.Email, "email");
            var displayName = string.IsNullOrWhiteSpace(request.DisplayName)
                ? email
                : B2CInput.RequireText(request.DisplayName, "display_name");

            var context = new B2CRegistrationContext(
                ExternalId: B2CInput.CustomerExternalId(request.CustomerId),
                EmailHash: EmailHashUtil.HashEmail(email),
                EmailVerified: request.EmailVerified);

            // user.id は登録時に認証器へ書き込まれ、後から変えられない。ユーザーは verify で作るが、
            // subject はここで決める。
            var existingSubject = await _userService.FindMemberSubjectAsync(client, context);
            var subject = existingSubject ?? Guid.NewGuid().ToString();

            var excludeCredentials = existingSubject == null
                ? []
                : (await _context.B2CPasskeyCredentials
                    .IgnoreQueryFilters()
                    .Where(c => c.EcAuthSubject == existingSubject && c.ClientId == client.Id)
                    .Select(c => c.CredentialId)
                    .ToListAsync())
                    .Select(id => new PublicKeyCredentialDescriptor(id))
                    .ToList();

            var challenge = await _challengeService.GenerateChallengeAsync(new IWebAuthnChallengeService.ChallengeRequest
            {
                Type = "registration",
                UserType = "b2c",
                Subject = subject,
                RpId = rpId,
                ClientId = client.Id,
                RegistrationContext = context
            });

            return new IB2CPasskeyService.RegistrationOptionsResult(challenge.SessionId, new CredentialCreateOptions
            {
                Rp = new PublicKeyCredentialRpEntity(rpId, RpName(client)),
                User = new Fido2User { Id = Encoding.UTF8.GetBytes(subject), Name = email, DisplayName = displayName },
                Challenge = WebEncoders.Base64UrlDecode(challenge.Challenge),
                PubKeyCredParams = PubKeyCredParam.Defaults,
                AuthenticatorSelection = new AuthenticatorSelection
                {
                    // ログインは識別子を渡さない discoverable credential だけなので必須にする。
                    // authenticatorAttachment は指定しない（スマートフォンやセキュリティキーも使える）。
                    ResidentKey = ResidentKeyRequirement.Required,
                    UserVerification = UserVerification
                },
                Attestation = AttestationConveyancePreference.None,
                ExcludeCredentials = excludeCredentials,
                Extensions = new AuthenticationExtensionsClientInputs { CredProps = true }
            });
        }

        public async Task<IB2CPasskeyService.RegistrationResult> VerifyRegistrationAsync(
            Client client, string sessionId, AuthenticatorAttestationRawResponse response, string? deviceName)
        {
            deviceName = string.IsNullOrWhiteSpace(deviceName) ? null : B2CInput.RequireText(deviceName, "device_name");
            var challenge = await FindRegistrationChallengeAsync(client, sessionId);
            var context = challenge.RegistrationContext!;
            var subject = challenge.Subject!;

            RegisteredPublicKeyCredential registered;
            try
            {
                registered = await CreateFido2(challenge.RpId!, RpName(client)).MakeNewCredentialAsync(new MakeNewCredentialParams
                {
                    AttestationResponse = response,
                    OriginalOptions = new CredentialCreateOptions
                    {
                        Challenge = WebEncoders.Base64UrlDecode(challenge.Challenge),
                        Rp = new PublicKeyCredentialRpEntity(challenge.RpId!, RpName(client)),
                        User = new Fido2User { Id = Encoding.UTF8.GetBytes(subject), Name = subject, DisplayName = subject },
                        PubKeyCredParams = PubKeyCredParam.Defaults,
                        AuthenticatorSelection = new AuthenticatorSelection { UserVerification = UserVerification }
                    },
                    // 重複はこのあと DB の一意制約と合わせて確かめる
                    IsCredentialIdUniqueToUserCallback = (_, _) => Task.FromResult(true)
                });
            }
            catch (Exception ex)
            {
                // 壊れた応答は Fido2VerificationException 以外の例外にもなる。ここでは DB に触らないので、
                // すべて入力の誤りとして扱ってよい。
                await DeleteChallengeAsync(challenge.Id);
                throw VerificationFailed(ex, client, sessionId);
            }

            var saved = await _context.ExecuteInRetryableUnitAsync(async (isRetry, ct) =>
            {
                var existing = await _context.B2CPasskeyCredentials
                    .IgnoreQueryFilters()
                    .AsNoTracking()
                    .FirstOrDefaultAsync(c => c.CredentialId == registered.Id, ct);
                if (existing != null)
                {
                    // コミット後に接続が切れて再試行になったときは、前回の試行で保存できている
                    return isRetry && existing.EcAuthSubject == subject && existing.ClientId == client.Id;
                }

                await using var transaction = await _context.Database.BeginTransactionAsync(ct);
                try
                {
                    // 退会とメールアドレス変更は、登録途中のチャレンジを消してから会員を探す。同じ行を保存と
                    // 同じトランザクションで消すことで、必ずどちらかが先になる。検証より先に消費すると、
                    // その間に済んだ退会や変更を、この保存が元に戻してしまう。
                    if (await DeleteChallengeAsync(challenge.Id, ct) == 0)
                    {
                        return false;
                    }

                    var user = await _userService.ResolveMemberAsync(client, context, subject);
                    if (user.Subject != subject)
                    {
                        // options の後に、同じ会員の登録や統合先の作成が済んだ。認証器には古い subject が
                        // 書き込まれているので保存できない（ログインで user handle が一致しなくなる）。
                        return false;
                    }

                    _context.B2CPasskeyCredentials.Add(new B2CPasskeyCredential
                    {
                        EcAuthSubject = subject,
                        ClientId = client.Id,
                        CredentialId = registered.Id,
                        PublicKey = registered.PublicKey,
                        SignCount = registered.SignCount,
                        AaGuid = registered.AaGuid,
                        Transports = registered.Transports?.Select(t => t.ToString().ToLowerInvariant()).ToArray() ?? [],
                        DeviceName = deviceName,
                        ResidentKey = response.ClientExtensionResults?.CredProps?.Rk
                    });
                    await _context.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return true;
                }
                catch (DbUpdateException ex) when (DatabaseResilience.IsUniqueConstraintViolation(ex))
                {
                    // 同じ会員の登録が同時に来て、相手が先に保存した
                    return false;
                }
            });

            if (!saved)
            {
                // ロールバックでチャレンジが戻っているので、改めて消費する
                await DeleteChallengeAsync(challenge.Id);
                _logger.LogWarning(VerifyFailedLogTemplate, client.ClientId, sessionId, "registration_conflict");
                throw new B2CPasskeyException("registration_conflict",
                    "登録の途中で会員の状態が変わりました。もう一度パスキーの登録をやり直してください。",
                    StatusCodes.Status409Conflict);
            }

            _logger.LogInformation("Registered B2C passkey. EcAuthSubject: {Subject}, ClientId: {ClientId}", subject, client.ClientId);
            return new IB2CPasskeyService.RegistrationResult(subject, WebEncoders.Base64UrlEncode(registered.Id));
        }

        public async Task<IB2CPasskeyService.AuthenticationOptionsResult> CreateAuthenticationOptionsAsync(Client client, string rpId)
        {
            rpId = ValidateClientAndRpId(client, rpId);
            var challenge = await _challengeService.GenerateChallengeAsync(new IWebAuthnChallengeService.ChallengeRequest
            {
                Type = "authentication",
                UserType = "b2c",
                RpId = rpId,
                ClientId = client.Id
            });

            return new IB2CPasskeyService.AuthenticationOptionsResult(challenge.SessionId, new AssertionOptions
            {
                Challenge = WebEncoders.Base64UrlDecode(challenge.Challenge),
                RpId = rpId,
                // 認証なしで呼べるので、登録の有無や件数が分かる値は返さない
                AllowCredentials = [],
                UserVerification = UserVerification
            });
        }

        public async Task<string> VerifyAuthenticationAsync(
            Client client, string sessionId, AuthenticatorAssertionRawResponse response)
        {
            var challenge = await TakeChallengeAsync(client, sessionId, "authentication");

            var credential = await _context.B2CPasskeyCredentials
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(c => c.CredentialId == response.RawId);
            if (credential == null)
            {
                // プラグインは unknown_credential を受けると、ブラウザの候補からそのパスキーを消す。
                // 管理画面とフロントは RP ID が同じで、端末の候補に両方が並ぶ。管理者のパスキーが
                // 選ばれたときは別のコードを返し、プラグインが選び直しを案内できるようにする。
                if (await _context.B2BPasskeyCredentials.IgnoreQueryFilters().AnyAsync(c => c.CredentialId == response.RawId))
                {
                    throw NotForThisSite(client, sessionId, "b2b_credential", "b2b_credential");
                }
                _logger.LogWarning(VerifyFailedLogTemplate, client.ClientId, sessionId, "unknown_credential");
                throw new B2CPasskeyException("unknown_credential", "このパスキーは登録されていません。");
            }

            // 同じドメインに B2C Client が複数あると RP ID が一致するので、署名の検証だけでは止まらない
            if (credential.ClientId != client.Id)
            {
                throw NotForThisSite(client, sessionId, "credential_client_mismatch");
            }

            // 誰がログインするかを事前に決めていないので user handle が必須（WebAuthn §7.2 Step 6）。
            // Fido2.NetLib は user handle が無いと所有者の照合を飛ばすため、ここで確かめる。
            if (response.Response?.UserHandle is not { Length: > 0 })
            {
                throw VerificationFailed(null, client, sessionId, "user_handle_missing");
            }

            VerifyAssertionResult result;
            try
            {
                result = await CreateFido2(challenge.RpId!, RpName(client)).MakeAssertionAsync(new MakeAssertionParams
                {
                    AssertionResponse = response,
                    OriginalOptions = new AssertionOptions
                    {
                        Challenge = WebEncoders.Base64UrlDecode(challenge.Challenge),
                        RpId = challenge.RpId,
                        AllowCredentials = [],
                        UserVerification = UserVerification
                    },
                    StoredPublicKey = credential.PublicKey,
                    StoredSignatureCounter = credential.SignCount,
                    IsUserHandleOwnerOfCredentialIdCallback = (args, _) =>
                        Task.FromResult(Encoding.UTF8.GetString(args.UserHandle) == credential.EcAuthSubject)
                });
            }
            catch (Exception ex)
            {
                throw VerificationFailed(ex, client, sessionId);
            }

            credential.SignCount = result.SignCount;
            credential.LastUsedAt = DateTimeOffset.UtcNow;
            await _context.SaveChangesAsync();

            _logger.LogInformation("Authenticated with B2C passkey. EcAuthSubject: {Subject}, ClientId: {ClientId}",
                credential.EcAuthSubject, client.ClientId);
            return credential.EcAuthSubject;
        }

        /// <summary>
        /// チャレンジを消費してから、この Client が発行したものかを確かめる。
        /// 検証より先に消費するので、失敗しても同じチャレンジは二度と使えない（EcAuth#545 を繰り返さない）。
        /// </summary>
        private async Task<WebAuthnChallenge> TakeChallengeAsync(Client client, string sessionId, string type)
        {
            var challenge = await _challengeService.TakeChallengeAsync(sessionId, "b2c", type);
            return EnsureIssuedTo(client, sessionId, challenge);
        }

        /// <summary>登録のチャレンジを消費せずに読む。消費は保存と同じトランザクションで行う。</summary>
        private async Task<WebAuthnChallenge> FindRegistrationChallengeAsync(Client client, string sessionId)
        {
            var challenge = await _context.WebAuthnChallenges
                .IgnoreQueryFilters()
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.SessionId == sessionId && c.UserType == "b2c" && c.Type == "registration");
            return EnsureIssuedTo(client, sessionId, challenge?.IsExpired == true ? null : challenge);
        }

        private Task<int> DeleteChallengeAsync(int id, CancellationToken ct = default) =>
            _context.WebAuthnChallenges.IgnoreQueryFilters().Where(c => c.Id == id).ExecuteDeleteAsync(ct);

        private WebAuthnChallenge EnsureIssuedTo(Client client, string sessionId, WebAuthnChallenge? challenge)
        {
            if (challenge == null || challenge.ClientId != client.Id)
            {
                _logger.LogWarning(VerifyFailedLogTemplate, client.ClientId, sessionId,
                    challenge == null ? "session_not_found" : "session_client_mismatch");
                throw new B2CPasskeyException("invalid_request", "セッションが見つからないか、有効期限が切れています。");
            }
            return challenge;
        }

        private static string ValidateClientAndRpId(Client client, string? rpId)
        {
            if (client.OrganizationId == null)
            {
                throw new B2CPasskeyException("invalid_request", "この Client ID では利用できません。");
            }
            // ドメイン名は大文字小文字を区別しない（RFC 4343）。ブラウザが返す小文字に揃える。
            rpId = B2CInput.RequireText(rpId, "rp_id").ToLowerInvariant();
            if (!client.AllowedRpIds.Contains(rpId, StringComparer.OrdinalIgnoreCase))
            {
                throw new B2CPasskeyException("invalid_request", $"rp_id が許可されていません: {rpId}");
            }
            return rpId;
        }

        private B2CPasskeyException NotForThisSite(
            Client client, string sessionId, string reason, string error = "invalid_request")
        {
            _logger.LogWarning(VerifyFailedLogTemplate, client.ClientId, sessionId, reason);
            return new B2CPasskeyException(error, "このパスキーは、お客様のログインには利用できません。");
        }

        private B2CPasskeyException VerificationFailed(
            Exception? ex, Client client, string sessionId, string reason = "fido2_error")
        {
            if (ex is Fido2VerificationException { Code: Fido2ErrorCode.UserVerificationRequirementNotMet })
            {
                reason = "user_verification_missing";
            }
            _logger.LogWarning(ex, VerifyFailedLogTemplate, client.ClientId, sessionId, reason);
            return new B2CPasskeyException("invalid_request", "パスキーの検証に失敗しました。");
        }

        private static string RpName(Client client) => client.Organization?.Name ?? "EcAuth";

        /// <summary>origin は RP ID ごとに違うので、検証のたびに作る（B2B と同じ許可範囲）。</summary>
        private IFido2 CreateFido2(string rpId, string rpName) => _fido2Factory(new Fido2Configuration
        {
            RPID = rpId,
            RPName = rpName,
            Origins = new HashSet<string>
            {
                $"https://{rpId}",
                $"https://{rpId}:8081", // 開発環境用ポート
                $"https://{rpId}:443"
            }
        });
    }
}
