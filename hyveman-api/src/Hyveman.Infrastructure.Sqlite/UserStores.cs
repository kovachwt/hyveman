using Dapper;
using Hyveman.Application;
using Hyveman.Domain;

namespace Hyveman.Infrastructure.Sqlite;

/// <summary>Web console users (docs/MULTI-USER.md).</summary>
public sealed class UserStore(SqliteDb db) : IUserStore
{
    public async Task<IReadOnlyList<UserRecord>> ListAsync(CancellationToken ct)
    {
        using var conn = StoreHelpers.Open(db);
        var rows = await conn.QueryAsync(new CommandDefinition(
            "SELECT * FROM users ORDER BY name", cancellationToken: ct));
        return rows.Select(Map).ToList();
    }

    public async Task<UserRecord?> GetAsync(string id, CancellationToken ct)
    {
        using var conn = StoreHelpers.Open(db);
        var r = await conn.QuerySingleOrDefaultAsync(new CommandDefinition(
            "SELECT * FROM users WHERE id = @id", new { id }, cancellationToken: ct));
        return r is null ? null : Map(r);
    }

    public async Task<UserRecord?> GetByNameAsync(string name, CancellationToken ct)
    {
        using var conn = StoreHelpers.Open(db);
        var r = await conn.QuerySingleOrDefaultAsync(new CommandDefinition(
            "SELECT * FROM users WHERE name = @name", new { name }, cancellationToken: ct));
        return r is null ? null : Map(r);
    }

    public async Task<UserRecord> CreateAsync(UserRecord user, CancellationToken ct)
    {
        using var conn = StoreHelpers.Open(db);
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO users(id, name, display_name, webauthn_user_handle, disabled, created, created_by)
            VALUES (@Id, @Name, @DisplayName, @Handle, @Disabled, @Created, @CreatedBy)
            """, new
        {
            user.Id, user.Name, user.DisplayName, Handle = user.WebAuthnUserHandle,
            Disabled = user.Disabled ? 1 : 0, Created = StoreHelpers.Fmt(user.Created), user.CreatedBy,
        }, cancellationToken: ct));
        return user;
    }

    public async Task<bool> SetDisabledAsync(string id, bool disabled, CancellationToken ct)
    {
        using var conn = StoreHelpers.Open(db);
        return await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE users SET disabled = @Disabled WHERE id = @id",
            new { id, Disabled = disabled ? 1 : 0 }, cancellationToken: ct)) > 0;
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        using var conn = StoreHelpers.Open(db);
        await conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM users WHERE id = @id", new { id }, cancellationToken: ct));
    }

    public async Task<int> CountAsync(CancellationToken ct)
    {
        using var conn = StoreHelpers.Open(db);
        return (int)await conn.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM users", cancellationToken: ct));
    }

    public async Task<int> CountEnabledAsync(CancellationToken ct)
    {
        using var conn = StoreHelpers.Open(db);
        return (int)await conn.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT COUNT(*) FROM users WHERE disabled = 0", cancellationToken: ct));
    }

    private static UserRecord Map(dynamic r) => new(
        (string)r.id, (string)r.name, (string?)r.display_name, (string)r.webauthn_user_handle,
        StoreHelpers.ToLong(r.disabled) == 1, StoreHelpers.Parse((string)r.created),
        (string?)r.created_by);
}

/// <summary>Single-use user invitations (docs/MULTI-USER.md); tokens are
/// stored hashed, never plaintext.</summary>
public sealed class InvitationStore(SqliteDb db) : IInvitationStore
{
    public async Task<(string Id, string RawToken)> CreateAsync(string? createdBy, string? forUserId,
        TimeSpan? lifetime, DateTimeOffset now, CancellationToken ct)
    {
        var raw = "inv_" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var id = StoreHelpers.RandomId("invite_", 18);
        using var conn = StoreHelpers.Open(db);
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO invitations(id, token_hash, created_by, for_user_id, created, expires_at)
            VALUES (@Id, @Hash, @CreatedBy, @ForUserId, @Created, @ExpiresAt)
            """, new
        {
            Id = id,
            Hash = StoreHelpers.HashToken(raw),
            CreatedBy = createdBy,
            ForUserId = forUserId,
            Created = StoreHelpers.Fmt(now),
            ExpiresAt = lifetime is { } l ? StoreHelpers.Fmt(now.Add(l)) : null,
        }, cancellationToken: ct));
        return (id, raw);
    }

    public async Task<InvitationRecord?> LookupAsync(string rawToken, CancellationToken ct)
    {
        var hash = StoreHelpers.HashToken(rawToken);
        using var conn = StoreHelpers.Open(db);
        var r = await conn.QuerySingleOrDefaultAsync(new CommandDefinition(
            "SELECT * FROM invitations WHERE token_hash = @hash", new { hash }, cancellationToken: ct));
        return r is null ? null : Map(r);
    }

    public async Task<bool> MarkConsumedAsync(string id, DateTimeOffset at, CancellationToken ct)
    {
        using var conn = StoreHelpers.Open(db);
        return await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE invitations SET consumed_at = @At WHERE id = @Id AND consumed_at IS NULL",
            new { Id = id, At = StoreHelpers.Fmt(at) }, cancellationToken: ct)) > 0;
    }

    public async Task<bool> RevokeAsync(string id, CancellationToken ct)
    {
        using var conn = StoreHelpers.Open(db);
        return await conn.ExecuteAsync(new CommandDefinition(
            "UPDATE invitations SET revoked = 1 WHERE id = @id AND revoked = 0",
            new { id }, cancellationToken: ct)) > 0;
    }

    public async Task<IReadOnlyList<InvitationRecord>> ListAsync(CancellationToken ct)
    {
        using var conn = StoreHelpers.Open(db);
        var rows = await conn.QueryAsync(new CommandDefinition(
            "SELECT * FROM invitations ORDER BY created DESC", cancellationToken: ct));
        return rows.Select(Map).ToList();
    }

    private static InvitationRecord Map(dynamic r) => new(
        (string)r.id, (string?)r.created_by, (string?)r.for_user_id,
        StoreHelpers.Parse((string)r.created), StoreHelpers.ParseOpt((string?)r.expires_at),
        StoreHelpers.ParseOpt((string?)r.consumed_at), StoreHelpers.ToLong(r.revoked) == 1);
}

/// <summary>Atomic user/passkey enrollment (API.md §8.1, SECURITY-REVIEW
/// 2026-08-14 M3/L3): the ceremony-gate re-checks (invite validity by raw
/// token + ceremony-bound id, users-table emptiness, target user), user
/// creation, passkey insert and invite consumption run in one BEGIN
/// IMMEDIATE transaction — the same pattern as <see cref="RegistrationUnit"/>.
/// SQLite serializes writers on the immediate lock, so two concurrent
/// verifies of the same invite serialize: the first consumes it, the second
/// sees consumed_at set and fails — one invite cannot create two accounts.</summary>
public sealed class UserEnrollmentUnit(SqliteDb db) : IUserEnrollmentUnit
{
    public async Task<UserEnrollmentResult> ExecuteAsync(UserEnrollmentRequest request, DateTimeOffset now,
        CancellationToken ct)
    {
        using var conn = StoreHelpers.Open(db);
        await conn.ExecuteAsync(new CommandDefinition("BEGIN IMMEDIATE", cancellationToken: ct));
        try
        {
            // Username uniqueness was pre-checked by the caller for a friendly
            // error; this transaction-local re-check (before any insert)
            // closes the TOCTOU window — users.name UNIQUE remains the
            // physical backstop.
            if (request.NewUser is not null)
            {
                var nameTaken = await conn.QuerySingleOrDefaultAsync(new CommandDefinition(
                    "SELECT 1 FROM users WHERE name = @Name", new { request.NewUser.Name },
                    cancellationToken: ct));
                if (nameTaken is not null)
                    return await FailAsync(conn, new(UserEnrollmentStatus.NameTaken), ct);
            }

            string userId;
            bool userCreated;

            switch (request.Mode)
            {
                case "setup":
                {
                    // Setup gate re-checked atomically (L3): a concurrent setup
                    // that already committed closes the window here.
                    var userCount = await conn.ExecuteScalarAsync<long>(new CommandDefinition(
                        "SELECT COUNT(*) FROM users", cancellationToken: ct));
                    if (userCount != 0)
                        return await FailAsync(conn, new(UserEnrollmentStatus.SetupClosed), ct);
                    await InsertUserAsync(conn, request.NewUser!, ct);
                    userId = request.NewUser!.Id;
                    userCreated = true;
                    break;
                }
                case "invite":
                {
                    // Invite re-validation at commit time (S8 + M3): the raw
                    // token must hash to a row that is neither revoked,
                    // consumed nor expired, and whose id matches the invite
                    // the ceremony was begun with.
                    var hash = StoreHelpers.HashToken(request.InviteToken ?? "");
                    var invite = await conn.QuerySingleOrDefaultAsync(new CommandDefinition(
                        "SELECT id, revoked, expires_at, consumed_at FROM invitations WHERE token_hash = @hash",
                        new { hash }, cancellationToken: ct));
                    if (invite is null
                        || (string)invite.id != request.InviteId
                        || StoreHelpers.ToLong(invite.revoked) == 1
                        || StoreHelpers.ParseOpt((string?)invite.consumed_at) is not null
                        || (StoreHelpers.ParseOpt((string?)invite.expires_at) is { } expiry && expiry <= now))
                        return await FailAsync(conn, new(UserEnrollmentStatus.InviteInvalid), ct);

                    await InsertUserAsync(conn, request.NewUser!, ct);
                    userId = request.NewUser!.Id;
                    userCreated = true;

                    // Consume inside the same transaction; the guard makes the
                    // single-use property explicit even if the check above
                    // were ever loosened (M3: the return value is honored).
                    var consumed = await conn.ExecuteAsync(new CommandDefinition(
                        "UPDATE invitations SET consumed_at = @At WHERE id = @Id AND consumed_at IS NULL",
                        new { Id = request.InviteId, At = StoreHelpers.Fmt(now) }, cancellationToken: ct));
                    if (consumed == 0)
                        return await FailAsync(conn, new(UserEnrollmentStatus.InviteInvalid), ct);
                    break;
                }
                case "user":
                {
                    // Authenticated add: the session user must still exist and
                    // be enabled at commit time.
                    var row = await conn.QuerySingleOrDefaultAsync(new CommandDefinition(
                        "SELECT id, disabled FROM users WHERE id = @id", new { id = request.ExistingUserId },
                        cancellationToken: ct));
                    if (row is null || StoreHelpers.ToLong(row.disabled) == 1)
                        return await FailAsync(conn, new(UserEnrollmentStatus.UserInvalid), ct);
                    userId = (string)row.id;
                    userCreated = false;
                    break;
                }
                default:
                    throw new InvalidOperationException($"unknown enrollment mode '{request.Mode}'");
            }

            // Race-free re-check of the exclude-credentials pass that ran
            // during attestation verification (passkeys.credential_id UNIQUE
            // remains the physical backstop).
            var credentialExists = await conn.QuerySingleOrDefaultAsync(new CommandDefinition(
                "SELECT 1 FROM passkeys WHERE credential_id = @CredentialId",
                new { request.Passkey.CredentialId }, cancellationToken: ct));
            if (credentialExists is not null)
                return await FailAsync(conn, new(UserEnrollmentStatus.CredentialExists), ct);

            await InsertPasskeyAsync(conn, request.Passkey with { UserId = userId }, ct);

            await conn.ExecuteAsync(new CommandDefinition("COMMIT", cancellationToken: ct));
            return new UserEnrollmentResult(UserEnrollmentStatus.Ok, userId, userCreated);
        }
        catch
        {
            try { await conn.ExecuteAsync(new CommandDefinition("ROLLBACK", cancellationToken: ct)); }
            catch { /* the connection may already be broken; the original error wins */ }
            throw;
        }
    }

    private static async Task InsertUserAsync(Microsoft.Data.Sqlite.SqliteConnection conn, UserRecord user,
        CancellationToken ct)
    {
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO users(id, name, display_name, webauthn_user_handle, disabled, created, created_by)
            VALUES (@Id, @Name, @DisplayName, @Handle, @Disabled, @Created, @CreatedBy)
            """, new
        {
            user.Id, user.Name, user.DisplayName, Handle = user.WebAuthnUserHandle,
            Disabled = user.Disabled ? 1 : 0, Created = StoreHelpers.Fmt(user.Created), user.CreatedBy,
        }, cancellationToken: ct));
    }

    private static async Task InsertPasskeyAsync(Microsoft.Data.Sqlite.SqliteConnection conn, PasskeyRecord p,
        CancellationToken ct)
    {
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO passkeys(id, user_id, name, credential_id, public_key, sign_count, created)
            VALUES (@Id, @UserId, @Name, @CredentialId, @PublicKey, @SignCount, @Created)
            """, new
        {
            p.Id, p.UserId, p.Name, p.CredentialId, p.PublicKey, p.SignCount, Created = StoreHelpers.Fmt(p.Created),
        }, cancellationToken: ct));
    }

    private static async Task<UserEnrollmentResult> FailAsync(
        Microsoft.Data.Sqlite.SqliteConnection conn, UserEnrollmentResult result, CancellationToken ct)
    {
        await conn.ExecuteAsync(new CommandDefinition("ROLLBACK", cancellationToken: ct));
        return result;
    }
}
