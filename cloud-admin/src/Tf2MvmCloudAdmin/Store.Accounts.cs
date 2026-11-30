using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;

namespace Tf2MvmCloudAdmin;

internal sealed partial class Store(Database database, TimeProvider clock)
{
    private const Role Everyone = Role.Creator | Role.Owner | Role.Admin | Role.Evaluator;
    private const Role Managers = Role.Creator | Role.Owner;
    private static readonly Regex UserNamePattern = new(@"\A[\p{L}\p{N}_.-]{2,40}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private sealed record Actor(long Id, string Username, string DisplayName, Role Roles)
    {
        public bool IsCreator => (Roles & Role.Creator) != 0;
    }

    internal sealed record Profile(long Id, string Username, string DisplayName, Role[] Roles);
    internal sealed record LoginResult(Profile User, string Session, DateTime ExpiresAt, string? ApiToken);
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
            if (AccountCount(db) > 0)
                return false;
            var username = ValidateUsername(bootstrapUser);
            var id = AddAccount(db, username, username, bootstrapPassword, Role.Creator, initialTokenPending: true);
            Audit(db, Now, id, "初始化制作者", id.ToString(), "由环境变量初始化");
            return true;
        });
    }

    public object AuthStatus(string? session) => database.Run(db => new
    {
        SetupRequired = AccountCount(db) == 0,
        User = SessionActor(db, session, Now) is { } actor ? ToProfile(actor) : null
    }, write: false);

    public LoginResult Setup(SetupRequest request) => database.Run(db =>
    {
        if (AccountCount(db) != 0)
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
        if (account is not { Disabled: false } || !VerifyPassword(request.Password, account))
            throw new ApiFailure(401, "用户名或密码无效，或账号已禁用。");
        var token = account.InitialTokenPending ? IssueApiToken(db, account.Actor.Id) : null;
        var now = Now;
        return StartSession(db, account.Actor, now, token);
    });

    public object Logout(string? session) => database.Run(db =>
    {
        if (session is { Length: 43 })
            db.Execute("DELETE FROM sessions WHERE session_hash = $hash", ("$hash", HashSecret(session)));
        return new { Ok = true };
    });

    public object Members(string? session) => Authenticated(session, Managers, (db, actor, _) =>
    {
        var weights = GetWeights(db);
        return db.All("""
            SELECT a.id, a.username, a.display_name, a.roles, a.is_disabled, a.token_hash IS NOT NULL,
                   (SELECT COUNT(*) FROM votes v WHERE v.account_id = a.id)
            FROM accounts a ORDER BY a.id
            """, reader =>
        {
            var target = ReadActor(reader);
            return new
            {
                target.Id, target.Username, target.DisplayName, Roles = Roles.List(target.Roles),
                IsDisabled = reader.GetBoolean(4), HasToken = reader.GetBoolean(5),
                VoteCount = reader.GetInt32(6), Weight = weights.Maximum(target.Roles),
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

        ProcessExpiredVotes(db, now, publish: false);
        RecalculateMemberVotes(db, id, now, publish: false);
        var version = Publish(db, now);
        Audit(db, now, actor.Id, disabled ? "熔断成员" : "启用成员", id.ToString(), $"{target.Actor.DisplayName} · v{version}");
        return new { Version = version };
    });

    public object ResetMemberPassword(string? session, long id, ResetPassword request) =>
        Authenticated(session, Managers, (db, actor, now) =>
        {
            var target = ManageableMember(db, actor, id);
            SetPassword(db, id, request.Password);
            Audit(db, now, actor.Id, "重置成员密码", id.ToString(), target.Actor.DisplayName);
            return new { Ok = true };
        });

    public object ChangeOwnPassword(string? session, ChangePassword request) =>
        Authenticated(session, Everyone, (db, actor, now) =>
        {
            var stored = CredentialsFor(db, "id", actor.Id)!;
            if (!VerifyPassword(request.CurrentPassword, stored))
                throw new ApiFailure(400, "当前密码不正确。");
            SetPassword(db, actor.Id, request.Password);
            Audit(db, now, actor.Id, "修改个人密码", actor.Id.ToString(), actor.DisplayName);
            return new { Ok = true };
        });

    public object RotateMemberToken(string? session, long id) => Authenticated(session, Managers, (db, actor, now) =>
    {
        var target = ManageableMember(db, actor, id);
        if (target.Disabled)
            throw new ApiFailure(409, "请先启用成员。");
        return RotateToken(db, actor, id, now);
    });

    public object RotateOwnToken(string? session) => Authenticated(session, Everyone, (db, actor, now) =>
        RotateToken(db, actor, actor.Id, now));

    private static object RotateToken(Queries db, Actor actor, long id, long now)
    {
        var token = IssueApiToken(db, id);
        Audit(db, now, actor.Id, "轮换客户端令牌", id.ToString(), "");
        return new { ApiToken = token };
    }

    private T Authenticated<T>(string? session, Role permitted, Func<Queries, Actor, long, T> action, bool write = true) =>
        database.Run(db =>
        {
            var now = Now;
            var actor = SessionActor(db, session, now) ?? throw new ApiFailure(401, "请先登录。");
            if ((actor.Roles & permitted) == 0)
                throw new ApiFailure(403, "当前身份无权执行此操作。");
            return action(db, actor, now);
        }, write);

    private static Actor? SessionActor(Queries db, string? session, long now) => session is { Length: 43 }
        ? db.One("""
            SELECT a.id, a.username, a.display_name, a.roles
            FROM sessions s JOIN accounts a ON a.id = s.account_id
            WHERE s.session_hash = $hash AND s.expires_at > $now AND a.is_disabled = 0
            """, ReadActor, ("$hash", HashSecret(session)), ("$now", now))
        : null;

    private static Actor? TokenActor(Queries db, string? token) => token is { Length: 50 } &&
        token.StartsWith("tf2mvm_", StringComparison.Ordinal)
        ? db.One("""
            SELECT id, username, display_name, roles FROM accounts
            WHERE token_hash = $hash AND is_disabled = 0
            """, ReadActor, ("$hash", HashSecret(token)))
        : null;

    private static long AccountCount(Queries db) => db.One("SELECT COUNT(*) FROM accounts", reader => reader.GetInt64(0));

    private static Actor ReadActor(SqliteDataReader reader) =>
        new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), (Role)reader.GetInt32(3));

    private static Profile ToProfile(Actor actor) => new(actor.Id, actor.Username, actor.DisplayName, Roles.List(actor.Roles));

    private static StoredCredentials? CredentialsFor(Queries db, string field, object value)
    {
        var condition = field == "id" ? "id = $value" : "username = $value";
        return db.One("""
            SELECT id, username, display_name, roles, salt, password_hash, is_disabled, initial_token_pending
            FROM accounts WHERE 
            """ + condition, reader => new StoredCredentials(ReadActor(reader), (byte[])reader[4],
                (byte[])reader[5], reader.GetBoolean(6), reader.GetBoolean(7)), ("$value", value));
    }

    private static StoredCredentials ManageableMember(Queries db, Actor actor, long id)
    {
        var target = CredentialsFor(db, "id", id) ?? throw new ApiFailure(404, "找不到该成员。");
        if (!CanManage(actor, target.Actor))
            throw new ApiFailure(403, "服主只能管理仅具备评价者身份的成员。");
        return target;
    }

    private static bool CanManage(Actor actor, Actor target) => actor.IsCreator || target.Roles == Role.Evaluator;

    private static void CheckGrant(Actor actor, Role roles)
    {
        if (!actor.IsCreator && roles != Role.Evaluator)
            throw new ApiFailure(403, "服主只能授予评价者身份。");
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
        bool initialTokenPending = false)
    {
        ValidatePassword(password);
        if (db.One("SELECT id FROM accounts WHERE username = $username", reader => reader.GetInt64(0),
                ("$username", username)) != 0)
            throw new ApiFailure(409, "该用户名已存在。");
        var salt = RandomNumberGenerator.GetBytes(16);
        return db.One("""
            INSERT INTO accounts (username, display_name, salt, password_hash, roles, initial_token_pending)
            VALUES ($username, $display, $salt, $hash, $roles, $pending) RETURNING id
            """, reader => reader.GetInt64(0), ("$username", username), ("$display", displayName), ("$salt", salt),
            ("$hash", PasswordHash(password!, salt)), ("$roles", (int)roles), ("$pending", initialTokenPending));
    }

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
        password is { Length: >= 8 and <= 256 } &&
        CryptographicOperations.FixedTimeEquals(PasswordHash(password, stored.Salt), stored.PasswordHash);

    private static byte[] PasswordHash(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, 150_000, HashAlgorithmName.SHA256, 32);

    private static byte[] HashSecret(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));
    private static string NewSecret() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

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
