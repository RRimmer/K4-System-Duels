using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace K4Duels;

internal sealed class GameData
{
    public Dictionary<ulong, Profile> Players { get; set; } = [];
    public Dictionary<string, Arena[]> Maps { get; set; } = [];
    public Dictionary<string, DuelRecord> Matches { get; set; } = [];
    public long? PruneBefore { get; set; }
    internal bool Empty => Players.Count == 0 && Maps.Count == 0 && Matches.Count == 0 && PruneBefore == null;

    // Data in this object consists of immutable points/arenas and independent profile copies.
    internal void Merge(GameData newer)
    {
        foreach (var (id, p) in newer.Players) Players[id] = p;
        foreach (var (map, list) in newer.Maps) Maps[map] = list;
        foreach (var (id, match) in newer.Matches) Matches[id] = match;
        if (newer.PruneBefore is long cutoff) PruneBefore = Math.Max(PruneBefore ?? cutoff, cutoff);
    }

    internal static GameData Legacy(string dir)
    {
        var data = new GameData();
        foreach (var (id, source) in StorageConfig.Read<Dictionary<ulong, Profile>>(dir, "players.json"))
        {
            if (source == null || source.LegacyHistory == null) throw new InvalidDataException("Invalid profile in players.json.");
            if (id == 0) continue;
            var p = source.Snapshot();
            if (p.Last is not { Valid: true }) p.Last = new();
            p.LegacyHistory = p.LegacyHistory.Select(line =>
            {
                var parts = line.Split("  ·  ", StringSplitOptions.None);
                if (parts.Length < 3) return "";
                string result = parts[^1].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                if (result is not ("Победа" or "Поражение" or "Ничья")) return "";
                return string.Join("  ·  ", parts[..^1]) + "  ·  " + result;
            }).Where(x => x.Length != 0).ToList();
            data.Players.Add(id, p);
        }
        foreach (var (map, arenas) in StorageConfig.Read<Dictionary<string, Arena[]>>(dir, "arenas.json"))
            data.Maps.Add(map.ToLowerInvariant(), arenas ?? throw new InvalidDataException("Missing arena list."));
        return data;
    }

    internal void Validate()
    {
        foreach (var (id, p) in Players)
        {
            if (id == 0 || p == null || p.Name == null || p.Name.Length > 128 || p.Wins < 0 || p.Losses < 0 || p.PendingXp < 0 || p.HeldXp < 0 || p.LastArena?.Length > 64 ||
                p.Last is not { Valid: true } || p.LegacyHistory == null || p.LegacyHistory.Any(l => l == null || l.Length > 512))
                throw new InvalidDataException("Invalid profile data.");
        }
        foreach (var (id, m) in Matches)
            if (m == null || id != m.Id || id.Length is 0 or > 64 || m.Player1 == 0 || m.RecordedAt is < 0 or > 253402300799999 ||
                m.Name1 == null || m.Name2 == null || m.Outcome is < -1 or > 1 || m.DurationMs < 0 || m.Stake < 0 ||
                m.Terms == null || m.Legacy == null && !m.Terms.Valid)
                throw new InvalidDataException("Invalid duel record.");
        foreach (var (map, arenas) in Maps)
        {
            if (string.IsNullOrWhiteSpace(map) || map.Length > 191 || arenas == null ||
                arenas.Any(a => a == null || !Arena.ValidName(a.Name) || a.Image?.Length > 64 || a.T is { Valid: false } || a.CT is { Valid: false }) ||
                arenas.Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != arenas.Length)
                throw new InvalidDataException("Invalid map or duplicate arena name.");
        }
    }
}

internal sealed class Database(string dir, StorageConfig config, int historyDays = 7)
{
    internal string Scope => config.Scope;
    internal string Stage { get; private set; } = "";
    internal string Target => config.Target;
    internal string RecoveryPath => Path.Combine(dir, "pending-" + Scope + ".json");
    private const int Version = 4;

    private DbConnection Open()
    {
        var db = config.Create(dir);
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private static DbCommand Query(DbConnection db, DbTransaction? tx, string text, params object?[] values)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = text;
        cmd.CommandTimeout = 5;
        for (int i = 0; i < values.Length; i++)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = "@p" + i;
            p.Value = values[i] ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        return cmd;
    }

    private static void Execute(DbConnection db, DbTransaction? tx, string text, params object?[] values)
    {
        using var cmd = Query(db, tx, text, values);
        cmd.ExecuteNonQuery();
    }

    private void Schema(DbConnection db)
    {
        var suffix = config.IsSqlite ? "" : " ENGINE=InnoDB DEFAULT CHARACTER SET=utf8mb4 COLLATE=utf8mb4_bin";
        if (config.IsSqlite) Execute(db, null, "PRAGMA journal_mode=WAL");
        string[] tables =
        [
            """
            CREATE TABLE IF NOT EXISTS k4_duels_meta (
                server_id VARCHAR(48) NOT NULL PRIMARY KEY, schema_version INT NOT NULL
            )
            """,
            """
            CREATE TABLE IF NOT EXISTS k4_duels_players (
                server_id VARCHAR(48) NOT NULL, steam_id VARCHAR(20) NOT NULL, player_name VARCHAR(128) NOT NULL,
                wins INT NOT NULL, losses INT NOT NULL, auto_accept INT NOT NULL, remember_choice INT NOT NULL,
                show_tips INT NOT NULL, arena_name VARCHAR(64), weapon_id INT NOT NULL, kit_id INT NOT NULL,
                mode_id INT NOT NULL, pending_xp INT NOT NULL DEFAULT 0, held_xp INT NOT NULL DEFAULT 0,
                auto_decline INT NOT NULL DEFAULT 0,
                PRIMARY KEY(server_id,steam_id)
            )
            """,
            """
            CREATE TABLE IF NOT EXISTS k4_duels_history (
                server_id VARCHAR(48) NOT NULL, steam_id VARCHAR(20) NOT NULL, position_id INT NOT NULL,
                description VARCHAR(512) NOT NULL, PRIMARY KEY(server_id,steam_id,position_id)
            )
            """,
            """
            CREATE TABLE IF NOT EXISTS k4_duels_matches (
                server_id VARCHAR(48) NOT NULL, match_id VARCHAR(64) NOT NULL, recorded_at BIGINT NOT NULL,
                payload TEXT NOT NULL, PRIMARY KEY(server_id,match_id)
            )
            """,
            """
            CREATE TABLE IF NOT EXISTS k4_duels_arenas (
                server_id VARCHAR(48) NOT NULL, map_name VARCHAR(191) NOT NULL, position_id INT NOT NULL,
                arena_name VARCHAR(64) NOT NULL, picture VARCHAR(64),
                t_x DOUBLE, t_y DOUBLE, t_z DOUBLE, t_pitch DOUBLE, t_yaw DOUBLE,
                ct_x DOUBLE, ct_y DOUBLE, ct_z DOUBLE, ct_pitch DOUBLE, ct_yaw DOUBLE,
                PRIMARY KEY(server_id,map_name,position_id), UNIQUE(server_id,map_name,arena_name)
            )
            """
        ];
        foreach (var sql in tables) Execute(db, null, sql + suffix);
    }

    // MySQL commits DDL implicitly, so upgrades run outside the data transaction. The probe makes a retry after a crash harmless.
    private static void EnsureColumn(DbConnection db, string column)
    {
        try
        {
            using var probe = Query(db, null, $"SELECT {column} FROM k4_duels_players WHERE 1=0");
            probe.ExecuteScalar();
            return;
        }
        catch (DbException) { }
        Execute(db, null, $"ALTER TABLE k4_duels_players ADD COLUMN {column} INT NOT NULL DEFAULT 0");
    }

    internal GameData Initialize()
    {
        string engine = config.IsSqlite ? "SQLite" : "MySQL";
        Stage = engine + " / настройки";
        config.Validate();
        Directory.CreateDirectory(dir);
        Stage = engine + " / подключение";
        using var db = Open();
        Stage = engine + " / создание таблиц";
        Schema(db);
        Stage = engine + " / проверка схемы";
        int? version;
        using (var check = Query(db, null, "SELECT schema_version FROM k4_duels_meta WHERE server_id=@p0", Scope))
            version = check.ExecuteScalar() is { } scalar ? Convert.ToInt32(scalar) : null;
        if (version == 1)
        {
            Stage = engine + " / обновление схемы";
            EnsureColumn(db, "pending_xp");
            Execute(db, null, "UPDATE k4_duels_meta SET schema_version=@p0 WHERE server_id=@p1", 2, Scope);
            version = 2;
        }
        if (version == 2)
        {
            Stage = engine + " / обновление схемы";
            EnsureColumn(db, "held_xp");
            Execute(db, null, "UPDATE k4_duels_meta SET schema_version=@p0 WHERE server_id=@p1", 3, Scope);
            version = 3;
        }
        // A new server ID can share an existing database with older installations.
        if (version == null)
        {
            EnsureColumn(db, "pending_xp");
            EnsureColumn(db, "held_xp");
        }
        if (version is 3 or null) EnsureColumn(db, "auto_decline");
        if (version == 3)
        {
            Execute(db, null, "UPDATE k4_duels_meta SET schema_version=@p0 WHERE server_id=@p1", Version, Scope);
            version = Version;
        }
        else if (version is not null && version != Version) throw new InvalidDataException("Unsupported schema version.");

        using var tx = db.BeginTransaction();
        if (version == null)
        {
            using var count = Query(db, tx, """
                SELECT (SELECT COUNT(*) FROM k4_duels_players WHERE server_id=@p0)
                     + (SELECT COUNT(*) FROM k4_duels_arenas WHERE server_id=@p0)
                     + (SELECT COUNT(*) FROM k4_duels_history WHERE server_id=@p0)
                     + (SELECT COUNT(*) FROM k4_duels_matches WHERE server_id=@p0)
                """, Scope);
            if (Convert.ToInt64(count.ExecuteScalar()) == 0 && config.ImportJson)
            {
                Stage = engine + " / импорт JSON";
                Apply(db, tx, GameData.Legacy(dir));
            }
            Execute(db, tx, "INSERT INTO k4_duels_meta(server_id,schema_version) VALUES(@p0,@p1)", Scope, Version);
        }

        var pending = File.Exists(RecoveryPath);
        if (pending)
        {
            Stage = engine + " / восстановление журнала";
            var batch = JsonSerializer.Deserialize<Recovery>(File.ReadAllText(RecoveryPath), StorageConfig.Json);
            if (batch == null || batch.Target != Target || batch.Scope != Scope || batch.Data == null)
                throw new InvalidDataException("Pending changes belong to a different database. Restore storage.jsonc first.");
            Apply(db, tx, batch.Data);
        }
        Stage = engine + " / загрузка данных";
        Prune(db, tx, DuelHistory.Cutoff(DuelHistory.NowMs, historyDays));
        var result = ReadState(db, tx);
        result.Validate();
        Stage = engine + " / завершение загрузки";
        tx.Commit();
        if (pending) File.Delete(RecoveryPath);
        return result;
    }

    internal sealed record Recovery(string Target, string Scope, GameData Data);
    internal void Journal(GameData data) => StorageConfig.AtomicFile(RecoveryPath, new Recovery(Target, Scope, data));

    internal void Write(GameData data)
    {
        if (data.Empty) return;
        data.Validate();
        Journal(data);
        using var db = Open();
        using var tx = db.BeginTransaction();
        Apply(db, tx, data);
        tx.Commit();
        File.Delete(RecoveryPath);
    }

    private void StoreMatch(DbConnection db, DbTransaction tx, DuelRecord match) =>
        Execute(db, tx, "REPLACE INTO k4_duels_matches(server_id,match_id,recorded_at,payload) VALUES(@p0,@p1,@p2,@p3)",
            Scope, match.Id, match.RecordedAt, JsonSerializer.Serialize(match));

    private void Prune(DbConnection db, DbTransaction tx, long cutoff) =>
        Execute(db, tx, "DELETE FROM k4_duels_matches WHERE server_id=@p0 AND recorded_at < @p1", Scope, cutoff);

    private void Apply(DbConnection db, DbTransaction tx, GameData data)
    {
        data.Validate();
        foreach (var match in data.Matches.Values) StoreMatch(db, tx, match);
        if (data.PruneBefore is long cutoff) Prune(db, tx, cutoff);
        foreach (var (steam, p) in data.Players)
        {
            string id = steam.ToString(CultureInfo.InvariantCulture);
            if (p.LegacyHistory.Count > 0)
                Execute(db, tx, "DELETE FROM k4_duels_history WHERE server_id=@p0 AND steam_id=@p1", Scope, id);
            Execute(db, tx, "DELETE FROM k4_duels_players WHERE server_id=@p0 AND steam_id=@p1", Scope, id);
            Execute(db, tx, """
                INSERT INTO k4_duels_players(server_id,steam_id,player_name,wins,losses,auto_accept,remember_choice,
                    show_tips,arena_name,weapon_id,kit_id,mode_id,pending_xp,held_xp,auto_decline)
                VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10,@p11,@p12,@p13,@p14)
                """, Scope, id, p.Name, p.Wins, p.Losses, p.AlwaysAccept ? 1 : 0, p.Remember ? 1 : 0,
                p.Tips ? 1 : 0, p.LastArena, p.Last.Weapon, (int)p.Last.Gear, (int)p.Last.Mode, p.PendingXp, p.HeldXp,
                p.AlwaysDecline ? 1 : 0);
            for (int i = 0; i < p.LegacyHistory.Count; i++)
                Execute(db, tx, """
                    INSERT INTO k4_duels_history(server_id,steam_id,position_id,description) VALUES(@p0,@p1,@p2,@p3)
                    """, Scope, id, i, p.LegacyHistory[i]);
        }
        foreach (var (map, arenas) in data.Maps)
        {
            Execute(db, tx, "DELETE FROM k4_duels_arenas WHERE server_id=@p0 AND map_name=@p1", Scope, map);
            for (int i = 0; i < arenas.Length; i++)
            {
                var a = arenas[i];
                Execute(db, tx, """
                    INSERT INTO k4_duels_arenas(server_id,map_name,position_id,arena_name,picture,
                        t_x,t_y,t_z,t_pitch,t_yaw,ct_x,ct_y,ct_z,ct_pitch,ct_yaw)
                    VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,@p7,@p8,@p9,@p10,@p11,@p12,@p13,@p14)
                    """, Scope, map, i, a.Name, a.Image, a.T?.X, a.T?.Y, a.T?.Z, a.T?.Pitch, a.T?.Yaw,
                    a.CT?.X, a.CT?.Y, a.CT?.Z, a.CT?.Pitch, a.CT?.Yaw);
            }
        }
    }

    private GameData ReadState(DbConnection db, DbTransaction tx)
    {
        static int Number(DbDataReader r, int column) => Convert.ToInt32(r.GetValue(column), CultureInfo.InvariantCulture);
        static ulong Steam(DbDataReader r) => ulong.Parse(r.GetString(0), CultureInfo.InvariantCulture);
        static string? Text(DbDataReader r, int column) => r.IsDBNull(column) ? null : r.GetString(column);
        static Point? Spawn(DbDataReader r, int c)
        {
            if (r.IsDBNull(c)) return null;
            float F(int index) => Convert.ToSingle(r.GetValue(index), CultureInfo.InvariantCulture);
            return new Point(F(c), F(c + 1), F(c + 2), F(c + 3), F(c + 4));
        }
        var result = new GameData();
        using (var cmd = Query(db, tx, """
            SELECT steam_id, player_name, wins, losses, auto_accept, remember_choice, show_tips, arena_name,
                weapon_id, kit_id, mode_id, pending_xp, held_xp, auto_decline FROM k4_duels_players WHERE server_id=@p0
            """, Scope))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                result.Players.Add(Steam(r), new Profile
                {
                    Name = r.GetString(1), Wins = Number(r, 2), Losses = Number(r, 3),
                    AlwaysAccept = Number(r, 4) != 0, Remember = Number(r, 5) != 0, Tips = Number(r, 6) != 0,
                    LastArena = Text(r, 7), Last = new(Number(r, 8), (Kit)Number(r, 9), (Mode)Number(r, 10)),
                    PendingXp = Number(r, 11), HeldXp = Number(r, 12), AlwaysDecline = Number(r, 13) != 0
                });
        }
        var old = new List<DuelRecord>();
        long importedAt = DuelHistory.NowMs;
        using (var cmd = Query(db, tx, """
            SELECT steam_id, description, position_id FROM k4_duels_history WHERE server_id=@p0
            """, Scope))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read()) old.Add(DuelRecord.Import(Steam(r), result.Players[Steam(r)].Name,
                Number(r, 2), r.GetString(1), importedAt));
        }
        if (old.Count > 0)
        {
            foreach (var match in old) StoreMatch(db, tx, match);
            Execute(db, tx, "DELETE FROM k4_duels_history WHERE server_id=@p0", Scope);
        }
        using (var cmd = Query(db, tx, """
            SELECT match_id, payload FROM k4_duels_matches WHERE server_id=@p0 ORDER BY recorded_at,match_id
            """, Scope))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read()) result.Matches.Add(r.GetString(0),
                JsonSerializer.Deserialize<DuelRecord>(r.GetString(1)) ?? throw new InvalidDataException("Invalid duel record."));
        }
        using (var cmd = Query(db, tx, """
            SELECT map_name, arena_name, picture, t_x,t_y,t_z,t_pitch,t_yaw,ct_x,ct_y,ct_z,ct_pitch,ct_yaw
            FROM k4_duels_arenas WHERE server_id=@p0 ORDER BY map_name,position_id
            """, Scope))
        using (var r = cmd.ExecuteReader())
        {
            Dictionary<string, List<Arena>> byMap = [];
            while (r.Read())
            {
                string key = r.GetString(0);
                if (!byMap.TryGetValue(key, out var list)) byMap[key] = list = [];
                list.Add(new Arena(Spawn(r, 3), Spawn(r, 8), r.GetString(1), Text(r, 2)));
            }
            foreach (var (map, list) in byMap) result.Maps.Add(map, list.ToArray());
        }
        return result;
    }

    internal static string Describe(Exception error)
    {
        var e = error.GetBaseException();
        string detail = Explain(e);
        var methods = new System.Diagnostics.StackTrace(e, false).GetFrames()
            .Select(f => f.GetMethod()).Where(m => m?.DeclaringType != null)
            .Select(m => m!.DeclaringType!.Name + "." + m.Name).Take(6);
        return detail + " [" + string.Join(" > ", methods) + "]";
    }

    private static string Explain(Exception e) => e switch
    {
        ArgumentNullException arg => $"ArgumentNullException, параметр {arg.ParamName ?? "?"}.",
        MySqlException mysql => $"MySQL #{mysql.Number}. Проверьте подключение, SSL, имя базы и права пользователя.",
        SqliteException sqlite => $"SQLite #{sqlite.SqliteErrorCode}. Проверьте файл, блокировку и права на каталог.",
        JsonException json => $"Ошибка JSON, строка {json.LineNumber + 1}, поле {json.Path}.",
        DllNotFoundException => "Не удалось загрузить SQLite. Проверьте runtimes и наличие libsqlite3.so.0 на Linux.",
        InvalidDataException => e.Message,
        _ => e.GetType().Name
    };
}
