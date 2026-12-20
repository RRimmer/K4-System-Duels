using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Admin;
using Microsoft.Extensions.Logging;

namespace K4Duels;


public sealed partial class Plugin
{
    private Dictionary<ulong, Profile> _profiles = [];
    private Dictionary<string, Arena[]> _arenas = [];
    private Settings _settings = new();
    private readonly DuelHistory _history = new();
    private long _nextPrune;
    private long HistoryCutoff => DuelHistory.Cutoff(DuelHistory.NowMs, _settings.HistoryDays);

    private Language _language = null!;
    private string L(string key, params object[] args) => _language.Get(key, args);
    private Database _database = null!;
    private SaveQueue? _queue;
    private Task<GameData>? _opening;
    private long _nextOpen;
    private string MapKey => Server.MapName.ToLowerInvariant();
    private Arena[] Arenas => _arenas.GetValueOrDefault(MapKey) ?? [];
    private bool Occupied(Arena a) => _matches.Any(m => m.Reserved == a);
    private IEnumerable<Arena> Free => Arenas.Where(a => a.Ready && !Occupied(a));
    private bool Creator(CCSPlayerController p) => _settings.Creators.Length > 0
        ? _settings.Creators.Contains(p.SteamID)
        : !string.IsNullOrWhiteSpace(_settings.CreatorPermission) && AdminManager.PlayerHasPermissions(p, _settings.CreatorPermission);


    private void RememberMatch(Match m, int? outcome)
    {
        var entry = new DuelRecord(Guid.NewGuid().ToString("N"), DuelHistory.NowMs,
            m.A.Id, m.B.Bot ? 0 : m.B.Id, m.A.Name, m.B.Name, MapKey, m.Arena.Name, m.Terms,
            m.Flow.ElapsedMs(m.KilledAt ?? Now), m.StakeReserved ? m.Flow.Xp : 0, m.Flow.Live, outcome, m.Flow.Practice);
        _history.Add(entry);
        _queue!.Match(entry);
    }

    private void StartStorage()
    {
        string dir = Path.GetFullPath(Path.Combine(ModuleDirectory, "..", "..", "configs", "plugins", "K4-System-Duels"));
        _settings = ConfigFiles.Load<Settings>(dir, "config");
        _language = Language.Load(ModuleDirectory, _settings.Language, warning => Logger.LogWarning("{Warning}", warning), dir);
        var cfg = ConfigFiles.Load<StorageConfig>(dir, "storage");
        cfg.PluginDir = ModuleDirectory;
        cfg.Validate();
        _database = new Database(dir, cfg, _settings.HistoryDays);
        Logger.LogInformation("K4 Duels SQL: {Type}, server {Scope}", cfg.Type, cfg.Scope);
        _opening = Task.Run(_database.Initialize);
    }

    private bool ReadyForPlay(CCSPlayerController p)
    {
        if (_queue != null) return true;
        Tell(p, L("error.db"));
        return false;
    }

    private void Warn(string message) => Logger.LogWarning("K4 Duels SQL: {Error} Изменения ожидают записи.", message);

    private void PollStorage()
    {
        if (_queue != null)
        {
            if (Environment.TickCount64 >= _nextPrune)
            {
                _nextPrune = Environment.TickCount64 + 60000;
                long cutoff = HistoryCutoff;
                if (_history.Prune(cutoff)) _queue.Prune(cutoff);
            }
            _queue.Poll(Warn);
            return;
        }
        if (_opening == null && Environment.TickCount64 >= _nextOpen) _opening = Task.Run(_database.Initialize);
        if (_opening is not { IsCompleted: true }) return;
        try
        {
            var data = _opening.GetAwaiter().GetResult();
            _profiles = data.Players;
            _arenas = data.Maps;
            foreach (var record in data.Matches.Values) _history.Add(record);
            _queue = new SaveQueue(_database);
            RecoverHeldStakes();
            Logger.LogInformation("K4 Duels SQL: загружено профилей {Players}, карт {Maps}", _profiles.Count, _arenas.Count);
        }
        catch (Exception e)
        {
            _nextOpen = Environment.TickCount64 + 15000;
            Logger.LogError("K4 Duels SQL: {Stage}. {Error} Повтор подключения через 15 секунд.", _database.Stage, Database.Describe(e));
        }
        finally { _opening = null; }
    }

    private void StopStorage()
    {
        try
        {
            _opening?.GetAwaiter().GetResult();
            _queue?.Flush(Warn);
        }
        catch (Exception e)
        {
            Logger.LogError("K4 Duels SQL: ошибка при выгрузке. {Error}", Database.Describe(e));
        }
    }

    private Profile Data(ulong id, string name)
    {
        if (!_profiles.TryGetValue(id, out var profile)) _profiles[id] = profile = new Profile();
        if (profile.Name != name)
        {
            profile.Name = name;
            _queue?.Player(id, profile);
        }
        return profile;
    }
    private Profile Data(CCSPlayerController p) => Data(p.SteamID, Safe(p.PlayerName));
    private void SavePlayers(params ulong[] ids)
    {
        foreach (ulong id in ids)
            if (_profiles.TryGetValue(id, out var profile)) _queue!.Player(id, profile);
        _queue!.Poll(Warn);
    }

    private string? SaveArena(Arena? previous, Arena? next)
    {
        var list = Arenas.ToList();
        if (previous != null && (!list.Remove(previous) || Occupied(previous)))
            return L("arena.reopen");
        if (next != null)
        {
            if (!Arena.ValidName(next.Name)) return L("arena.length");
            if (list.Any(x => Arena.Same(x.Name, next.Name))) return L("arena.duplicate");
            if (!next.Ready) return L("arena.distance");
            if (previous != null) list.Insert(Array.IndexOf(Arenas, previous), next);
            else list.Add(next);
        }
        if (_queue == null) return L("error.dbWait");
        string map = MapKey;
        var entries = list.ToArray();
        if (entries.Length == 0) _arenas.Remove(map);
        else _arenas[map] = entries;
        _queue.Map(map, entries);
        _queue.Poll(Warn);
        _hits.Clear();
        RefreshArenas();
        return null;
    }
}
