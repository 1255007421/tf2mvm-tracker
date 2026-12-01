using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;

namespace Tf2MvmCloudAdmin;

internal sealed partial class Store(Database database, TimeProvider clock)
{
    private const Role Voters = Role.Creator | Role.Owner | Role.Admin | Role.Evaluator;
    private const Role Managers = Role.Creator | Role.Owner;
    private const string NoVotingRole = "当前账号尚未获得评价身份，请联系管理员授衔";
    private static readonly Regex UserNamePattern = new(@"\A[\p{L}\p{N}_.-]{2,40}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private sealed record Actor(long Id, string Username, string DisplayName, Role Roles)
    {
        public bool IsCreator => (Roles & Role.Creator) != 0;
        public bool CanVote => (Roles & Voters) != 0;
        public long? SteamId64 { get; init; }
    }

    internal sealed record Profile(long Id, string Username, string DisplayName, Role[] Roles, string? SteamId64);
    internal sealed record LoginResult(Profile User, string Session, DateTime ExpiresAt, string? ApiToken);
    internal sealed record SteamState(long? BindAccountId);
    private sealed record StoredCredentials(Actor Actor, byte[] Salt, byte[] PasswordHash, bool Disabled,
        bool InitialTokenPending);

    private long Now => clock.GetUtcNow().ToUnixTimeMilliseconds();
    private static DateTime Utc(long milliseconds) => DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime;

    public void Initialize(string? bootstrapUser, string? bootstrapPassword)
    {
        database.Initialize(Now);
        if (string.IsNullOrEmpty(bootstrapUser) && string.IsNullOrEmpty(bootstrapPassword))
            return;
        database.Run(db =>
        {
            if (HasCreator(db))
                return false;
            var username = ValidateUsername(bootstrapUser);
            var id = AddAccount(db, username, username, bootstrapPassword, Role.Creator, initialTokenPending: true);
            Audit(db, Now, id, "初始化制作者", id.ToString(), "由环境变量初始化");
            return true;
        });
    }

    public object AuthStatus(string? session) => database.Run(db => new
    {
        SetupRequired = !HasCreator(db),
        User = SessionActor(db, session, Now) is { } actor ? ToProfile(actor) : null
    }, write: false);

    public LoginResult Setup(SetupRequest request) => database.Run(db =>
    {
        if (HasCreator(db))
            throw new ApiFailure(409, "制作者已完成初始化。");
        var username = ValidateUsername(request.Username);
        var displayName = DisplayName(request.DisplayName);
        var id = AddAccount(db, username, displayName, request.Password, Role.Creator);
        var token = IssueApiToken(db, id);
        var now = Now;
        Audit(db, now, id, "初始化制作者", id.ToString(), displayName);
        return StartSession(db, new Actor(id, username, displayName, Role.Creator), now, token);
    });

    public LoginResult Login(Credentials request) => database.Run(db =>
    {
        var username = Input.Text(request.Username, 40);
        var account = CredentialsFor(db, "username", username);
        if (account is { Disabled: false, PasswordHash.Length: 0 })
            throw new ApiFailure(401, "该账号未设置密码，请使用 Steam 登录。");
        if (account is not { Disabled: false } || !VerifyPassword(request.Password, account))
            throw new ApiFailure(401, "用户名或密码无效，或账号已禁用。");
        var token = account.InitialTokenPending ? IssueApiToken(db, account.Actor.Id) : null;
        var now = Now;
        return StartSession(db, account.Actor, now, token);
    });

    public void SaveSteamState(string nonce, TimeSpan lifetime, bool bind, string? session) => database.Run(db =>
    {
        var now = Now;
        var actor = bind ? SessionActor(db, session, now) ?? throw new ApiFailure(401, "请先登录。") : null;
        if (actor?.SteamId64 is not null)
            throw new ApiFailure(409, "当前账号已绑定 Steam。");
        return db.Execute("""
            INSERT INTO openid_states (nonce, expires_at, bind_account_id) VALUES ($nonce, $expires, $account)
            """, ("$nonce", nonce), ("$expires", now + (long)lifetime.TotalMilliseconds), ("$account", actor?.Id));
    });

    public SteamState? ConsumeSteamState(string nonce) => database.Run(db => db.One("""
        DELETE FROM openid_states WHERE nonce = $nonce AND expires_at > $now RETURNING bind_account_id
        """, reader => new SteamState(reader.IsDBNull(0) ? null : reader.GetInt64(0)), ("$nonce", nonce), ("$now", Now)));

    public void BindSteam(string? session, long accountId, long steamId) => Authenticated(session, null, (db, actor, now) =>
    {
        if (actor.Id != accountId)
            throw new ApiFailure(403, "请使用发起绑定的账号完成 Steam 验证。");
        if (actor.SteamId64 is not null)
            throw new ApiFailure(409, "当前账号已绑定 Steam。");
        if (CredentialsFor(db, "steam_id", steamId) is not null)
            throw new ApiFailure(409, "该 Steam 账号已被其他成员绑定。");
        db.Execute("UPDATE accounts SET steam_id = $steam WHERE id = $id", ("$steam", steamId), ("$id", accountId));
        db.Execute("DELETE FROM openid_states WHERE bind_account_id = $id", ("$id", accountId));
        if (db.Execute("UPDATE votes SET revoked = 1, updated_at = $now WHERE account_id = $id AND steam_id = $steam AND revoked = 0",
                ("$now", now), ("$id", accountId), ("$steam", steamId)) != 0)
        {
            ProcessExpiredVotes(db, now, publish: false);
            Recalculate(db, [steamId], now);
            Publish(db, now);
        }
        Audit(db, now, actor.Id, "绑定Steam", accountId.ToString(), Input.SteamId(steamId));
        return true;
    });

    public object UnbindMemberSteam(string? session, long id) => Authenticated(session, Role.Creator, (db, actor, now) =>
    {
        var target = ManageableMember(db, actor, id);
        if (target.Actor.SteamId64 is null)
            return new { Ok = true };
        if (target.PasswordHash.Length == 0)
            throw new ApiFailure(409, "请先为该成员设置密码再解绑 Steam，防止账号无法登录。");
        db.Execute("UPDATE accounts SET steam_id = NULL WHERE id = $id", ("$id", id));
        Audit(db, now, actor.Id, "解绑Steam", id.ToString(), Input.SteamId(target.Actor.SteamId64.Value));
        return new { Ok = true };
    });

    public LoginResult? TryLoginWithSteam(long steamId) => database.Run(db => ExistingSteamLogin(db, steamId, Now));

    public LoginResult RegisterWithSteam(long steamId, string? nickname) => database.Run(db =>
    {
        var now = Now;
        if (ExistingSteamLogin(db, steamId, now) is { } existing)
            return existing;
        var steamName = Input.SteamId(steamId);
        var username = "steam_" + steamName;
        while (UsernameTaken(db, username))
            username = $"steam_{steamName}_{NewSecret()[..8]}";
        var displayName = Input.Text(nickname, 80);
        if (displayName.Length == 0)
            displayName = "Steam_" + steamName;
        var id = AddAccount(db, username, displayName, null, Role.None, initialTokenPending: true, steamId: steamId);
        Audit(db, now, id, "Steam注册", id.ToString(), steamName);
        return StartSession(db, new Actor(id, username, displayName, Role.None) { SteamId64 = steamId }, now, null);
    });

    private static LoginResult? ExistingSteamLogin(Queries db, long steamId, long now)
    {
        var stored = CredentialsFor(db, "steam_id", steamId);
        if (stored is null)
            return null;
        if (stored.Disabled)
            throw new ApiFailure(403, "该 Steam 账号已禁用。");
        return StartSession(db, stored.Actor, now, null);
    }

    public object ClientMe(string? token) => database.Run(db =>
    {
        var actor = RequireClientActor(db, token);
        return new { actor.Id, actor.Username, actor.DisplayName, actor.SteamId64, Roles = Roles.List(actor.Roles), actor.CanVote };
    }, write: false);

    public object Logout(string? session) => database.Run(db =>
    {
        if (session is { Length: 43 })
            db.Execute("DELETE FROM sessions WHERE session_hash = $hash", ("$hash", HashSecret(session)));
        return new { Ok = true };
    });

    public object Members(string? session) => Authenticated(session, Voters, (db, actor, _) =>
    {
        var weights = GetWeights(db);
        return db.All("""
            SELECT a.id, a.username, a.display_name, a.roles, a.is_disabled, a.token_hash IS NOT NULL,
                   (SELECT COUNT(*) FROM votes v WHERE v.account_id = a.id), a.steam_id
            FROM accounts a ORDER BY a.id
            """, reader =>
        {
            var target = ReadActor(reader);
            return new
            {
                target.Id, target.Username, target.DisplayName, Roles = Roles.List(target.Roles),
                IsDisabled = reader.GetBoolean(4), HasToken = reader.GetBoolean(5),
                VoteCount = reader.GetInt32(6), Weight = weights.Maximum(target.Roles),
                SteamId64 = reader.IsDBNull(7) ? null : Input.SteamId(reader.GetInt64(7)),
                CanManage = CanManage(actor, target)
            };
        });
    }, write: false);

    public object CreateMember(string? session, MemberRequest request) => Authenticated(session, Managers, (db, actor, now) =>
    {
        var roles = Roles.Parse(request.Roles);
        CheckGrant(actor, roles);
        var username = ValidateUsername(request.Username);
        var displayName = DisplayName(request.DisplayName);
        var id = AddAccount(db, username, displayName, request.Password, roles);
        var token = IssueApiToken(db, id);
        Audit(db, now, actor.Id, "创建成员", id.ToString(), $"{displayName} ({roles})");
        return new { Id = id, ApiToken = token };
    });

    public object UpdateMember(string? session, long id, MemberUpdate request) => Authenticated(session, Managers, (db, actor, now) =>
    {
        var target = ManageableMember(db, actor, id);
        var roles = Roles.Parse(request.Roles);
        CheckGrant(actor, roles);
        var displayName = DisplayName(request.DisplayName);
        if ((roles & Role.Creator) == 0)
            ProtectLastCreator(db, target);
        if (roles != target.Actor.Roles || displayName != target.Actor.DisplayName)
        {
            db.Execute("UPDATE accounts SET display_name = $name, roles = $roles WHERE id = $id",
                ("$name", displayName), ("$roles", (int)roles), ("$id", id));
            if (roles != target.Actor.Roles)
                RecalculateMemberVotes(db, id, now);
            Audit(db, now, actor.Id, "修改成员", id.ToString(), $"{displayName} ({roles})");
        }
        return new { Ok = true };
    });

    public object SetDisabled(string? session, long id, DisabledRequest request) => Authenticated(session, Managers, (db, actor, now) =>
    {
        var target = ManageableMember(db, actor, id);
        var disabled = request.IsDisabled ?? throw new ApiFailure(400, "请选择账号状态。");
        if (disabled == target.Disabled)
            return new { Version = State(db).Version };
        SetMemberDisabled(db, target, disabled);

        ProcessExpiredVotes(db, now, publish: false);
        RecalculateMemberVotes(db, id, now, publish: false);
        var version = Publish(db, now);
        Audit(db, now, actor.Id, disabled ? "熔断成员" : "启用成员", id.ToString(), $"{target.Actor.DisplayName} · v{version}");
        return new { Version = version };
    });

    private static void SetMemberDisabled(Queries db, StoredCredentials target, bool disabled)
    {
        var id = target.Actor.Id;
        if (disabled)
        {
            ProtectLastCreator(db, target);
            db.Execute("UPDATE accounts SET is_disabled = 1, token_hash = NULL, initial_token_pending = 0 WHERE id = $id",
                ("$id", id));
            RevokeSessions(db, id);
        }
        else
        {
            db.Execute("UPDATE accounts SET is_disabled = 0 WHERE id = $id", ("$id", id));
        }
    }

    public object ResetMemberPassword(string? session, long id, ResetPassword request) =>
        Authenticated(session, Managers, (db, actor, now) =>
        {
            var target = ManageableMember(db, actor, id);
            SetPassword(db, id, request.Password);
            Audit(db, now, actor.Id, "重置成员密码", id.ToString(), target.Actor.DisplayName);
            return new { Ok = true };
        });

    public object ChangeOwnPassword(string? session, ChangePassword request) =>
        Authenticated(session, null, (db, actor, now) =>
        {
            var stored = CredentialsFor(db, "id", actor.Id)!;
            if (!VerifyPassword(request.CurrentPassword, stored))
                throw new ApiFailure(400, "当前密码不正确。");
            SetPassword(db, actor.Id, request.Password);
            Audit(db, now, actor.Id, "修改个人密码", actor.Id.ToString(), actor.DisplayName);
            return new { Ok = true };
        });

    public Profile UpdateProfile(string? session, ProfileUpdate request) => Authenticated(session, null, (db, actor, now) =>
    {
        var displayName = DisplayName(request.DisplayName);
        var username = request.Username?.Trim() ?? actor.Username;
        if (username != actor.Username)
        {
            username = ValidateUsername(username);
            if (UsernameTaken(db, username, actor.Id))
                throw new ApiFailure(409, "该用户名已存在。");
        }
        if (displayName == actor.DisplayName && username == actor.Username)
            return ToProfile(actor);
        db.Execute("UPDATE accounts SET username = $username, display_name = $display WHERE id = $id",
            ("$username", username), ("$display", displayName), ("$id", actor.Id));
        Audit(db, now, actor.Id, "修改个人资料", actor.Id.ToString(), $"{actor.Username} → {username} · {displayName}");
        return ToProfile(actor with { Username = username, DisplayName = displayName });
    });

    public object RotateMemberToken(string? session, long id) => Authenticated(session, Managers, (db, actor, now) =>
    {
        var target = ManageableMember(db, actor, id);
        if (target.Disabled)
            throw new ApiFailure(409, "请先启用成员。");
        return RotateToken(db, actor, id, now);
    });

    public object RotateOwnToken(string? session) => Authenticated(session, null, (db, actor, now) =>
        RotateToken(db, actor, actor.Id, now));

    private static object RotateToken(Queries db, Actor actor, long id, long now)
    {
        var token = IssueApiToken(db, id);
        Audit(db, now, actor.Id, "轮换客户端令牌", id.ToString(), "");
        return new { ApiToken = token };
    }

    private T Authenticated<T>(string? session, Role? permitted, Func<Queries, Actor, long, T> action,
        bool write = true, bool commit = true) =>
        database.Run(db =>
        {
            var now = Now;
            var actor = SessionActor(db, session, now) ?? throw new ApiFailure(401, "请先登录。");
            if (permitted is { } roles && (actor.Roles & roles) == 0)
                throw new ApiFailure(403, actor.CanVote ? "当前身份无权执行此操作。" : NoVotingRole);
            return action(db, actor, now);
        }, write, commit);

    private static Actor? SessionActor(Queries db, string? session, long now) => session is { Length: 43 }
        ? db.One("""
            SELECT a.id, a.username, a.display_name, a.roles, a.steam_id
            FROM sessions s JOIN accounts a ON a.id = s.account_id
            WHERE s.session_hash = $hash AND s.expires_at > $now AND a.is_disabled = 0
            """, reader => ReadActorWithSteam(reader, 4), ("$hash", HashSecret(session)), ("$now", now))
        : null;

    private static Actor? TokenActor(Queries db, string? token) => token is { Length: 50 } &&
        token.StartsWith("tf2mvm_", StringComparison.Ordinal)
        ? db.One("""
            SELECT id, username, display_name, roles, steam_id FROM accounts
            WHERE token_hash = $hash AND is_disabled = 0
            """, reader => ReadActorWithSteam(reader, 4),
            ("$hash", HashSecret(token)))
        : null;

    private static Actor RequireClientActor(Queries db, string? token) =>
        TokenActor(db, token) ?? throw new ApiFailure(401, "客户端令牌无效。");

    private static Actor RequireVotingRole(Actor actor) =>
        actor.CanVote ? actor : throw new ApiFailure(403, NoVotingRole);

    private static bool HasCreator(Queries db) =>
        db.One("SELECT 1 FROM accounts WHERE (roles & $role) != 0 LIMIT 1",
            reader => reader.GetBoolean(0), ("$role", (int)Role.Creator));

    private static Actor ReadActor(SqliteDataReader reader) =>
        new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), (Role)reader.GetInt32(3));

    private static Actor ReadActorWithSteam(SqliteDataReader reader, int steamColumn) =>
        ReadActor(reader) with { SteamId64 = reader.IsDBNull(steamColumn) ? null : reader.GetInt64(steamColumn) };

    private static Profile ToProfile(Actor actor) => new(actor.Id, actor.Username, actor.DisplayName, Roles.List(actor.Roles),
        actor.SteamId64 is { } steamId ? Input.SteamId(steamId) : null);

    private static StoredCredentials? CredentialsFor(Queries db, string field, object value)
    {
        var condition = field switch
        {
            "id" => "id = $value",
            "username" => "username = $value",
            "steam_id" => "steam_id = $value",
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };
        return db.One("""
            SELECT id, username, display_name, roles, salt, password_hash, is_disabled, initial_token_pending, steam_id
            FROM accounts WHERE 
            """ + condition, reader => new StoredCredentials(ReadActorWithSteam(reader, 8), (byte[])reader[4],
                (byte[])reader[5], reader.GetBoolean(6), reader.GetBoolean(7)), ("$value", value));
    }

    private static StoredCredentials ManageableMember(Queries db, Actor actor, long id, int missingStatus = 404)
    {
        var target = CredentialsFor(db, "id", id) ?? throw new ApiFailure(missingStatus, $"找不到成员 {id}。");
        if (!CanManage(actor, target.Actor))
            throw new ApiFailure(403, "运营者只能管理无评价身份或仅具备评价者身份的成员。");
        return target;
    }

    private static bool CanManage(Actor actor, Actor target) =>
        actor.IsCreator || ((actor.Roles & Role.Owner) != 0 && target.Roles is Role.None or Role.Evaluator);

    private static void CheckGrant(Actor actor, Role roles)
    {
        if (!actor.IsCreator && roles is not (Role.None or Role.Evaluator))
            throw new ApiFailure(403, "运营者只能授予或撤销评价者身份。");
    }

    private static void ProtectLastCreator(Queries db, StoredCredentials target)
    {
        if (target is { Disabled: false, Actor.IsCreator: true } &&
            db.One("SELECT COUNT(*) FROM accounts WHERE is_disabled = 0 AND (roles & 1) != 0",
                reader => reader.GetInt64(0)) <= 1)
            throw new ApiFailure(409, "必须保留至少一个启用的制作者账号。");
    }

    private static string ValidateUsername(string? username)
    {
        var value = username?.Trim() ?? "";
        if (!UserNamePattern.IsMatch(value))
            throw new ApiFailure(400, "用户名须为 2 至 40 个字母、数字、下划线、点或连字符。");
        return value;
    }

    private static string DisplayName(string? name)
    {
        var value = name?.Trim() ?? "";
        if (value.Length is < 1 or > 80)
            throw new ApiFailure(400, "显示名须为 1 至 80 个字符。");
        return value;
    }

    private static long AddAccount(Queries db, string username, string displayName, string? password, Role roles,
        bool initialTokenPending = false, long? steamId = null)
    {
        if (steamId is null)
            ValidatePassword(password);
        if (UsernameTaken(db, username))
            throw new ApiFailure(409, "该用户名已存在。");
        var salt = steamId is null ? RandomNumberGenerator.GetBytes(16) : [];
        var hash = steamId is null ? PasswordHash(password!, salt) : [];
        return db.One("""
            INSERT INTO accounts (username, display_name, salt, password_hash, roles, initial_token_pending, steam_id)
            VALUES ($username, $display, $salt, $hash, $roles, $pending, $steam) RETURNING id
            """, reader => reader.GetInt64(0), ("$username", username), ("$display", displayName), ("$salt", salt),
            ("$hash", hash), ("$roles", (int)roles), ("$pending", initialTokenPending), ("$steam", steamId));
    }

    private static bool UsernameTaken(Queries db, string username, long? exceptId = null) =>
        db.One("SELECT 1 FROM accounts WHERE username = $username AND ($except IS NULL OR id <> $except)",
            reader => reader.GetBoolean(0), ("$username", username), ("$except", exceptId));

    private static void SetPassword(Queries db, long id, string? password)
    {
        ValidatePassword(password);
        var salt = RandomNumberGenerator.GetBytes(16);
        db.Execute("UPDATE accounts SET salt = $salt, password_hash = $hash WHERE id = $id",
            ("$salt", salt), ("$hash", PasswordHash(password!, salt)), ("$id", id));
        RevokeSessions(db, id);
    }

    private static void ValidatePassword(string? password)
    {
        if (password is not { Length: >= 8 and <= 256 })
            throw new ApiFailure(400, "密码须为 8 至 256 个字符。");
    }

    private static bool VerifyPassword(string? password, StoredCredentials stored) =>
        stored.PasswordHash.Length > 0 && password is { Length: >= 8 and <= 256 } &&
        CryptographicOperations.FixedTimeEquals(PasswordHash(password, stored.Salt), stored.PasswordHash);

    private static byte[] PasswordHash(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, 150_000, HashAlgorithmName.SHA256, 32);

    private static byte[] HashSecret(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));
    internal static string NewSecret() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    private static string IssueApiToken(Queries db, long id)
    {
        var token = "tf2mvm_" + NewSecret();
        db.Execute("UPDATE accounts SET token_hash = $hash, initial_token_pending = 0 WHERE id = $id",
            ("$hash", HashSecret(token)), ("$id", id));
        return token;
    }

    private static LoginResult StartSession(Queries db, Actor actor, long now, string? token)
    {
        var session = NewSecret();
        var expires = now + (long)TimeSpan.FromHours(12).TotalMilliseconds;
        db.Execute("INSERT INTO sessions (session_hash, account_id, expires_at) VALUES ($hash, $id, $expires)",
            ("$hash", HashSecret(session)), ("$id", actor.Id), ("$expires", expires));
        return new LoginResult(ToProfile(actor), session, Utc(expires), token);
    }

    private static void RevokeSessions(Queries db, long id) =>
        db.Execute("DELETE FROM sessions WHERE account_id = $id", ("$id", id));

    private static void Audit(Queries db, long now, long? actor, string action, string target, string detail) =>
        db.Execute("INSERT INTO audit (occurred_at, actor_id, action, target, detail) VALUES ($now, $actor, $action, $target, $detail)",
            ("$now", now), ("$actor", actor), ("$action", action), ("$target", target), ("$detail", detail));
}
