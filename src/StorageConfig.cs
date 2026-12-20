using System.Data.Common;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MySqlConnector;

namespace K4Duels;

internal sealed class MySqlSettings
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 3306;
    public string Database { get; set; } = "k4";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string SslMode { get; set; } = "VerifyFull";
}

internal sealed class StorageConfig
{
    public string Type { get; set; } = "sqlite";
    public string ServerId { get; set; } = "default";
    public string SqliteFile { get; set; } = "duels.db";
    public bool ImportJson { get; set; } = true;
    public MySqlSettings MySql { get; set; } = new();

    internal static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new ArenaListConverter() }, WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, PropertyNameCaseInsensitive = true
    };
    internal static T Read<T>(string dir, string name, bool create = false) where T : new()
    {
        var path = Path.Combine(dir, name);
        if (!File.Exists(path))
        {
            var defaults = new T();
            if (create) AtomicFile(path, defaults);
            return defaults;
        }
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? throw new InvalidDataException(name);
    }

    internal static void AtomicFile<T>(string path, T data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, data, Json);
            stream.Flush(true);
        }
        File.Move(tmp, path, true);
    }

    internal bool IsSqlite => string.Equals(Type?.Trim(), "sqlite", StringComparison.OrdinalIgnoreCase);
    internal void Validate()
    {
        if (string.IsNullOrEmpty(ServerId) || ServerId.Length > 48 || ServerId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new InvalidDataException("ServerId must contain 1-48 letters, digits, - or _.");
        if (IsSqlite)
        {
            if (string.IsNullOrWhiteSpace(SqliteFile) || SqliteFile.Length > 128 ||
                SqliteFile.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '_' and not '-' and not '.') ||
                Path.GetExtension(SqliteFile).ToLowerInvariant() is not (".db" or ".sqlite" or ".sqlite3"))
                throw new InvalidDataException("SqliteFile must be a database file name inside the plugin config directory.");
            return;
        }
        if (!string.Equals(Type?.Trim(), "mysql", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Storage Type must be sqlite or mysql.");
        if (MySql == null || string.IsNullOrWhiteSpace(MySql.Host) || string.IsNullOrWhiteSpace(MySql.Username) ||
            string.IsNullOrWhiteSpace(MySql.Database) || MySql.Port is < 1 or > 65535 ||
            !Enum.TryParse<MySqlSslMode>(MySql.SslMode, true, out var ssl) || !Enum.IsDefined(ssl))
            throw new InvalidDataException("Check MySql.Host, Port, Username, Database and SslMode in storage.jsonc.");
    }

    internal string Scope => ServerId.ToLowerInvariant();
    internal string Target => IsSqlite ? "sqlite/" + SqliteFile : $"mysql/{MySql.Host}:{MySql.Port}/{MySql.Database}";
    internal string? PluginDir { get; set; }
    internal static string? NativePath(string? moduleDir, string? location, bool linux)
    {
        // A provider loaded from a stream has an empty Assembly.Location.
        string? folder = !string.IsNullOrWhiteSpace(moduleDir) ? moduleDir : Path.GetDirectoryName(location);
        if (string.IsNullOrWhiteSpace(folder)) return null;
        return Path.Combine(folder, "runtimes", linux ? "linux-x64" : "win-x64", "native",
            linux ? "libe_sqlite3.so" : "e_sqlite3.dll");
    }

    private static readonly object ProviderLock = new();
    private static bool _ready;
    private static bool _resolverSet;
    private static IntPtr _library;
    private void EnsureProvider()
    {
        lock (ProviderLock)
        {
            if (_ready) return;
            var provider = typeof(SQLitePCL.SQLite3Provider_e_sqlite3).Assembly;
            var linux = OperatingSystem.IsLinux();
            var bundled = NativePath(PluginDir, provider.Location, linux);
            if (!_resolverSet && (linux || OperatingSystem.IsWindows()))
            {
                if (bundled != null) NativeLibrary.TryLoad(bundled, out _library);
                if (_library == IntPtr.Zero && linux) NativeLibrary.TryLoad("libsqlite3.so.0", out _library);
                if (_library != IntPtr.Zero)
                {
                    try
                    {
                        NativeLibrary.SetDllImportResolver(provider, (name, _, _) =>
                            name == "e_sqlite3" ? _library : IntPtr.Zero);
                    }
                    catch (InvalidOperationException)
                    {
                        // The host has already registered a resolver for this assembly.
                        NativeLibrary.Free(_library);
                        _library = IntPtr.Zero;
                    }
                    _resolverSet = true;
                }
            }
            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_e_sqlite3());
            _ready = true;
        }
    }

    internal DbConnection Create(string dir)
    {
        Validate();
        if (IsSqlite)
        {
            EnsureProvider();
            return new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(dir, SqliteFile), Pooling = false, DefaultTimeout = 4,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString());
        }
        var secret = Environment.GetEnvironmentVariable("K4_DUELS_MYSQL_PASSWORD");
        return new MySqlConnection(new MySqlConnectionStringBuilder
        {
            Server = MySql.Host, Port = (uint)MySql.Port, UserID = MySql.Username,
            Password = string.IsNullOrEmpty(secret) ? MySql.Password ?? "" : secret, Database = MySql.Database,
            SslMode = Enum.Parse<MySqlSslMode>(MySql.SslMode, true), ConnectionTimeout = 5,
            DefaultCommandTimeout = 5, MaximumPoolSize = 2, CharacterSet = "utf8mb4",
            AllowLoadLocalInfile = false
        }.ConnectionString);
    }
}
