using IdentityProvider.Data;
using IdentityProvider.Models;
using IdpUtilities;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace IdentityProvider.Services
{
    /// <inheritdoc cref="IB2CMemberService"/>
    /// <remarks>
    /// クエリフィルターは使わず、認証済みの Client で明示的に絞る（<see cref="UserService"/> と同じ流儀）。
    /// </remarks>
    public class B2CMemberService : IB2CMemberService
    {
        private readonly EcAuthDbContext _context;
        private readonly ILogger<B2CMemberService> _logger;

        public B2CMemberService(EcAuthDbContext context, ILogger<B2CMemberService> logger)
        {
            _context = context;
            _logger = logger;
        }

        public async Task<(string? Subject, IReadOnlyList<B2CPasskeyCredential> Passkeys)> GetPasskeysAsync(
            Client client, string customerId)
        {
            var subject = await FindSubjectAsync(client, B2CInput.CustomerExternalId(customerId));
            if (subject == null)
            {
                return (null, []);
            }
            return (subject, await PasskeysOf(client, subject).AsNoTracking().OrderBy(c => c.Id).ToListAsync());
        }

        public async Task<bool> DeletePasskeyAsync(Client client, string customerId, string credentialId)
        {
            var externalId = B2CInput.CustomerExternalId(customerId);
            byte[] id;
            try
            {
                id = WebEncoders.Base64UrlDecode(credentialId ?? "");
            }
            catch (FormatException)
            {
                return false;
            }

            var subject = await FindSubjectAsync(client, externalId);
            if (subject == null
                || await PasskeysOf(client, subject).Where(c => c.CredentialId == id).ExecuteDeleteAsync() == 0)
            {
                return false;
            }
            _logger.LogInformation("Deleted B2C passkey. EcAuthSubject: {Subject}, ClientId: {ClientId}", subject, client.ClientId);
            return true;
        }

        public async Task ChangeEmailAsync(Client client, string customerId, string email)
        {
            var externalId = B2CInput.CustomerExternalId(customerId);
            var emailHash = EmailHashUtil.HashEmail(B2CInput.RequireText(email, "email"));

            // 登録の途中なら、古いメールアドレスのまま完了して「確認済み」に戻るのを防ぐ。
            // 登録が保存中なら、その完了を待ってから下の更新に進む。
            var sameEmail = JsonProperty(nameof(B2CRegistrationContext.EmailHash), emailHash);
            await PendingRegistrationsOf(client, externalId)
                .Where(c => !c.RegistrationContextJson!.Contains(sameEmail))
                .ExecuteDeleteAsync();

            var subject = await FindSubjectAsync(client, externalId);
            var now = DateTimeOffset.UtcNow;
            await _context.EcAuthUsers
                .IgnoreQueryFilters()
                .Where(u => u.Subject == subject && u.EmailHash != emailHash)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(u => u.EmailHash, emailHash)
                    .SetProperty(u => u.VerifiedEmailHash, (string?)null)
                    .SetProperty(u => u.EmailVerifiedAt, (DateTimeOffset?)null)
                    .SetProperty(u => u.UpdatedAt, now));
        }

        public async Task DeleteMemberAsync(Client client, string customerId)
        {
            var externalId = B2CInput.CustomerExternalId(customerId);
            var issuerKey = B2CIssuerKey.ForClient(client.ClientId);

            var outcome = await _context.ExecuteInRetryableUnitAsync(async ct =>
            {
                await using var transaction = await _context.Database.BeginTransactionAsync(ct);

                // 残すと、退会の後に登録が完了してユーザーが復活しうる。まだユーザーが無い会員の分もここで消える。
                // 登録が保存中なら、その完了を待ってから会員を探す。
                await PendingRegistrationsOf(client, externalId).ExecuteDeleteAsync(ct);

                var subject = await FindSubjectAsync(client, externalId);
                if (subject == null)
                {
                    await transaction.CommitAsync(ct);
                    return "not_found";
                }

                // 同じユーザーに付いた 2 人の会員が同時に退会すると、互いに相手が残っていると見て、どちらも
                // ユーザーを消さない。先に行をロックして 1 件ずつ処理する。
                await _context.EcAuthUsers
                    .IgnoreQueryFilters()
                    .Where(u => u.Subject == subject)
                    .ExecuteUpdateAsync(set => set.SetProperty(u => u.UpdatedAt, DateTimeOffset.UtcNow), ct);

                // 退会の通知が遅れている間に同じ人が再入会すると、確認済みメールアドレスの一致で、
                // 1 人のユーザーに新旧の会員が付く。古い退会の再送で現役の会員を消さない。
                var hasOtherMember = await _context.EcAuthUserIdentities
                    .IgnoreQueryFilters()
                    .AnyAsync(i => i.EcAuthSubject == subject && i.IssuerKey == issuerKey && i.ExternalId != externalId, ct);
                if (hasOtherMember)
                {
                    await _context.EcAuthUserIdentities
                        .IgnoreQueryFilters()
                        .Where(i => i.IssuerKey == issuerKey && i.ExternalId == externalId)
                        .ExecuteDeleteAsync(ct);
                }
                else
                {
                    // subject に外部キーが無いテーブル。identity・パスキー・外部 IdP のトークンはユーザーと連動して消える。
                    // subject には索引も無い。ユーザーは Client ごとに分かれているので、索引のある client_id でも絞る。
                    await _context.AccessTokens
                        .IgnoreQueryFilters()
                        .Where(t => t.ClientId == client.Id && t.Subject == subject && t.SubjectType == SubjectType.B2C)
                        .ExecuteDeleteAsync(ct);
                    await _context.AuthorizationCodes
                        .IgnoreQueryFilters()
                        .Where(c => c.ClientId == client.Id && c.Subject == subject && c.SubjectType == SubjectType.B2C)
                        .ExecuteDeleteAsync(ct);
                    await _context.EcAuthUsers
                        .IgnoreQueryFilters()
                        .Where(u => u.Subject == subject)
                        .ExecuteDeleteAsync(ct);
                }
                await transaction.CommitAsync(ct);
                return hasOtherMember ? "identity_only" : "deleted";
            });

            _logger.LogInformation("B2C member withdrawal processed. ClientId: {ClientId}, Outcome: {Outcome}", client.ClientId, outcome);
        }

        private Task<string?> FindSubjectAsync(Client client, string externalId)
        {
            var issuerKey = B2CIssuerKey.ForClient(client.ClientId);
            return _context.EcAuthUserIdentities
                .IgnoreQueryFilters()
                .Where(i => i.IssuerKey == issuerKey && i.ExternalId == externalId)
                .Select(i => (string?)i.EcAuthSubject)
                .FirstOrDefaultAsync();
        }

        private IQueryable<B2CPasskeyCredential> PasskeysOf(Client client, string subject) =>
            _context.B2CPasskeyCredentials
                .IgnoreQueryFilters()
                .Where(c => c.EcAuthSubject == subject && c.ClientId == client.Id);

        private IQueryable<WebAuthnChallenge> PendingRegistrationsOf(Client client, string externalId)
        {
            var sameMember = JsonProperty(nameof(B2CRegistrationContext.ExternalId), externalId);
            return _context.WebAuthnChallenges
                .IgnoreQueryFilters()
                .Where(c => c.UserType == "b2c" && c.ClientId == client.Id
                    && c.RegistrationContextJson != null && c.RegistrationContextJson.Contains(sameMember));
        }

        /// <summary>
        /// <see cref="WebAuthnChallenge.RegistrationContextJson"/> の中の 1 項目。値だけで探すと、
        /// ほかの項目に同じハッシュが入ったときに取り違える。
        /// </summary>
        private static string JsonProperty(string name, string value) => $"\"{name}\":\"{value}\"";
    }
}
