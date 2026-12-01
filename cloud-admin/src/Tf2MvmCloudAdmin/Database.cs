using Microsoft.Data.Sqlite;

namespace Tf2MvmCloudAdmin;

internal sealed class Database(string filename)
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = filename,
        ForeignKeys = true,
        DefaultTimeout = 10
    }.ToString();

    public void Initialize(long now)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filename))!);
        // Rebuilding the parent table must not delete or rewrite its child rows.
        // This unpooled migration connection is the only one that suspends foreign keys.
        var migrationConnection = new SqliteConnectionStringBuilder(_connectionString)
        {
            ForeignKeys = false,
            Pooling = false
        };
        using var connection = new SqliteConnection(migrationConnection.ToString());
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA journal_mode=WAL;";
            command.ExecuteNonQuery();
        }
        using var transaction = connection.BeginTransaction(deferred: false);
        var db = new Queries(connection, transaction);
        db.Execute(Schema);
        if (!db.All("PRAGMA table_info(accounts)", reader => reader.GetString(1)).Contains("steam_id"))
            db.Execute("ALTER TABLE accounts ADD COLUMN steam_id INTEGER");
        db.Execute("CREATE UNIQUE INDEX IF NOT EXISTS accounts_steam_id ON accounts(steam_id) WHERE steam_id IS NOT NULL");
        if (!db.All("PRAGMA table_info(openid_states)", reader => reader.GetString(1)).Contains("bind_account_id"))
            db.Execute("ALTER TABLE openid_states ADD COLUMN bind_account_id INTEGER REFERENCES accounts(id) ON DELETE CASCADE");

        if (!db.All("PRAGMA table_info(players_pool)", reader => reader.GetString(1)).Contains("nickname"))
        {
            db.Execute("CREATE TABLE players_pool_new " + PlayersPoolDefinition);
            db.Execute("""
                INSERT INTO players_pool_new (steam_id, nickname, latest_sighting_id, pinned_reason, updated_at)
                SELECT p.steam_id, COALESCE(s.nickname, ''), p.latest_sighting_id, p.pinned_reason, COALESCE(s.seen_at, 0)
                FROM players_pool p LEFT JOIN sightings s ON s.id = p.latest_sighting_id;
                DROP TABLE players_pool;
                ALTER TABLE players_pool_new RENAME TO players_pool;
                """);
            if (db.One("PRAGMA foreign_key_check", _ => true))
                throw new InvalidOperationException("玩家池迁移后检测到外键违例。");
        }
        var voteColumns = db.All("PRAGMA table_info(votes)", reader => reader.GetString(1));
        if (!voteColumns.Contains("map"))
            db.Execute("ALTER TABLE votes ADD COLUMN map TEXT NOT NULL DEFAULT ''");
        if (!voteColumns.Contains("mission"))
            db.Execute("ALTER TABLE votes ADD COLUMN mission TEXT NOT NULL DEFAULT ''");
        db.Execute("""
            CREATE INDEX IF NOT EXISTS openid_states_bind_account ON openid_states(bind_account_id);
            CREATE INDEX IF NOT EXISTS players_pool_override_by ON players_pool(override_by);
            CREATE INDEX IF NOT EXISTS players_pool_latest_sighting ON players_pool(latest_sighting_id);
            CREATE INDEX IF NOT EXISTS votes_sighting ON votes(sighting_id);
            CREATE INDEX IF NOT EXISTS audit_actor ON audit(actor_id);
            """);
        db.Execute("INSERT OR IGNORE INTO settings (id, updated_at) VALUES (1, $now)", ("$now", now));
        transaction.Commit();
    }

    public T Run<T>(Func<Queries, T> operation, bool write = true, bool commit = true)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: !write);
        var result = operation(new Queries(connection, transaction));
        if (commit)
            transaction.Commit();
        else
            transaction.Rollback();
        return result;
    }

    private const string PlayersPoolDefinition = """
        (
          steam_id INTEGER PRIMARY KEY,
          nickname TEXT NOT NULL DEFAULT '',
          latest_sighting_id INTEGER REFERENCES sightings(id) ON DELETE SET NULL,
          pinned_reason TEXT NOT NULL DEFAULT '',
          override_tier TEXT CHECK(override_tier IS NULL OR override_tier IN ('Red','Orange','Yellow','Green','Reliable')),
          override_reason TEXT NOT NULL DEFAULT '',
          override_by INTEGER REFERENCES accounts(id),
          override_at INTEGER,
          updated_at INTEGER NOT NULL DEFAULT 0
        )
        """;

    private static readonly string Schema = $$"""
        CREATE TABLE IF NOT EXISTS settings (
          id INTEGER PRIMARY KEY CHECK(id = 1),
          version INTEGER NOT NULL DEFAULT 0,
          updated_at INTEGER NOT NULL,
          require_token INTEGER NOT NULL DEFAULT 0,
          creator_weight REAL NOT NULL DEFAULT 3,
          owner_weight REAL NOT NULL DEFAULT 3,
          admin_weight REAL NOT NULL DEFAULT 2,
          evaluator_weight REAL NOT NULL DEFAULT 1,
          red_threshold REAL NOT NULL DEFAULT 8,
          orange_threshold REAL NOT NULL DEFAULT 5,
          yellow_threshold REAL NOT NULL DEFAULT 2,
          reliable_threshold REAL NOT NULL DEFAULT 12
        );
        CREATE TABLE IF NOT EXISTS accounts (
          id INTEGER PRIMARY KEY,
          username TEXT NOT NULL COLLATE NOCASE UNIQUE,
          display_name TEXT NOT NULL,
          salt BLOB NOT NULL,
          password_hash BLOB NOT NULL,
          roles INTEGER NOT NULL,
          is_disabled INTEGER NOT NULL DEFAULT 0,
          token_hash BLOB UNIQUE,
          initial_token_pending INTEGER NOT NULL DEFAULT 0,
          steam_id INTEGER
        );
        CREATE TABLE IF NOT EXISTS openid_states (
          nonce TEXT PRIMARY KEY,
          expires_at INTEGER NOT NULL,
          bind_account_id INTEGER REFERENCES accounts(id) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS sessions (
          session_hash BLOB PRIMARY KEY,
          account_id INTEGER NOT NULL REFERENCES accounts(id),
          expires_at INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS sessions_account ON sessions(account_id);
        CREATE INDEX IF NOT EXISTS sessions_expiration ON sessions(expires_at);
        CREATE TABLE IF NOT EXISTS sightings (
          id INTEGER PRIMARY KEY,
          account_id INTEGER NOT NULL REFERENCES accounts(id),
          reporter_steam_id INTEGER NOT NULL,
          steam_id INTEGER NOT NULL,
          nickname TEXT NOT NULL,
          map TEXT NOT NULL,
          mission TEXT NOT NULL,
          server_name TEXT NOT NULL,
          seen_at INTEGER NOT NULL,
          local_tier TEXT,
          local_reason TEXT NOT NULL DEFAULT '',
          UNIQUE(account_id, reporter_steam_id, steam_id, map, mission, server_name, seen_at)
        );
        CREATE INDEX IF NOT EXISTS sightings_player ON sightings(steam_id, seen_at DESC, id DESC);
        CREATE INDEX IF NOT EXISTS sightings_member ON sightings(account_id, steam_id, seen_at DESC, id DESC);
        CREATE TABLE IF NOT EXISTS players_pool {{PlayersPoolDefinition}};
        CREATE TABLE IF NOT EXISTS votes (
          account_id INTEGER NOT NULL REFERENCES accounts(id),
          steam_id INTEGER NOT NULL REFERENCES players_pool(steam_id),
          direction TEXT NOT NULL CHECK(direction IN ('Positive', 'Negative')),
          reason TEXT NOT NULL,
          updated_at INTEGER NOT NULL,
          expires_at INTEGER,
          revoked INTEGER NOT NULL DEFAULT 0,
          expired_processed INTEGER NOT NULL DEFAULT 0,
          sighting_id INTEGER REFERENCES sightings(id),
          map TEXT NOT NULL DEFAULT '',
          mission TEXT NOT NULL DEFAULT '',
          PRIMARY KEY(account_id, steam_id)
        );
        CREATE INDEX IF NOT EXISTS votes_player ON votes(steam_id);
        CREATE INDEX IF NOT EXISTS votes_expiration ON votes(expires_at)
          WHERE expires_at IS NOT NULL AND revoked = 0 AND expired_processed = 0;
        CREATE TABLE IF NOT EXISTS aggregates (
          steam_id INTEGER PRIMARY KEY REFERENCES players_pool(steam_id),
          tier TEXT NOT NULL,
          reason TEXT NOT NULL,
          positive_weight REAL NOT NULL,
          negative_weight REAL NOT NULL,
          vote_count INTEGER NOT NULL,
          distinct_negative_matches INTEGER NOT NULL,
          concentrated INTEGER NOT NULL,
          updated_at INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS aggregates_tier ON aggregates(tier);
        CREATE TABLE IF NOT EXISTS audit (
          id INTEGER PRIMARY KEY,
          occurred_at INTEGER NOT NULL,
          actor_id INTEGER REFERENCES accounts(id),
          action TEXT NOT NULL,
          target TEXT NOT NULL,
          detail TEXT NOT NULL
        );
        """;
}

internal sealed class Queries(SqliteConnection connection, SqliteTransaction transaction)
{
    public int Execute(string sql, params (string Name, object? Value)[] args)
    {
        using var command = Command(sql, args);
        return command.ExecuteNonQuery();
    }

    public T? One<T>(string sql, Func<SqliteDataReader, T> read, params (string Name, object? Value)[] args)
    {
        using var command = Command(sql, args);
        using var reader = command.ExecuteReader();
        return reader.Read() ? read(reader) : default;
    }

    public List<T> All<T>(string sql, Func<SqliteDataReader, T> read, params (string Name, object? Value)[] args)
    {
        using var command = Command(sql, args);
        using var reader = command.ExecuteReader();
        var result = new List<T>();
        while (reader.Read())
            result.Add(read(reader));
        return result;
    }

    private SqliteCommand Command(string sql, (string Name, object? Value)[] args)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in args)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}
