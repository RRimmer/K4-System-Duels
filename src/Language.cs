using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace K4Duels;

internal sealed class Settings
{
    public string Language { get; set; } = "ru";
    public string CreatorPermission { get; set; } = "@css/root";
    public ulong[] Creators { get; set; } = [];
    public int MinPlayers { get; set; } = 4;
    public int InviteCooldown { get; set; } = 30;
    public string LiveTimeoutResult
    {
        get;
        set => field = value?.Trim().ToUpperInvariant() switch { "HP" => "HP", "DRAW" => "DRAW", _ => "CT" };
    } = "CT";
    public bool FreeLookBeforeStart { get; set; } = true;
    public int HistoryDays { get; set => field = value >= 1 ? value : 7; } = 7;
    public int ArenaMargin { get; set; } = 550;
}

internal static class ConfigFiles
{
    internal static string Resource(string name)
    {
        using var stream = typeof(ConfigFiles).Assembly.GetManifestResourceStream("Duels." + name)
            ?? throw new InvalidDataException("Missing embedded defaults: " + name);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
    internal static T Load<T>(string dir, string name) where T : new()
    {
        string path = Path.Combine(dir, name + ".jsonc");
        if (!File.Exists(path))
        {
            string template = Resource(name + ".example.jsonc");
            string previous = Path.ChangeExtension(path, ".json");
            if (File.Exists(previous))
            {
                string input = File.ReadAllText(previous);
                var old = JsonNode.Parse(input, new JsonNodeOptions { PropertyNameCaseInsensitive = true }, Options)?.AsObject()
                    ?? throw new InvalidDataException(previous);
                var model = JsonSerializer.Deserialize<T>(input, StorageConfig.Json) ?? throw new InvalidDataException(previous);
                if (model is StorageConfig database) database.Validate();
                var comments = new Dictionary<string, string>();
                string last = "";
                foreach (string line in template.Split('\n').Select(l => l.Trim()))
                {
                    if (line.StartsWith("//")) last = line;
                    else if (line.StartsWith('"')) comments[line.Split('"')[1]] = last;
                }
                var merged = JsonNode.Parse(template, documentOptions: Options)!.AsObject();
                Merge(merged, old);
                template = Regex.Replace(merged.ToJsonString(StorageConfig.Json), @"(?m)^([ ]*)""(\w+)"":", m =>
                    comments.TryGetValue(m.Groups[2].Value, out var note) ? m.Groups[1].Value + note + "\n" + m.Value : m.Value);
            }
            Directory.CreateDirectory(dir);
            File.WriteAllText(path + ".tmp", template, new UTF8Encoding(false));
            File.Move(path + ".tmp", path);
        }
        return StorageConfig.Read<T>(dir, name + ".jsonc");
    }

    private static void Merge(JsonObject dest, JsonObject legacy)
    {
        foreach (var (prop, value) in legacy)
        {
            var key = dest.Select(x => x.Key).FirstOrDefault(k => k.Equals(prop, StringComparison.OrdinalIgnoreCase)) ?? prop;
            if (value is JsonObject nested && dest[key] is JsonObject inner) Merge(inner, nested);
            else dest[key] = value?.DeepClone();
        }
    }
}

internal sealed class Language
{
    private readonly Dictionary<string,string> words = new(StringComparer.Ordinal);
    internal string Get(string key, params object[] args)
    {
        if (!words.TryGetValue(key, out string? value)) return key;
        return args.Length == 0 ? value : string.Format(CultureInfo.InvariantCulture, value, args);
    }

    internal static Language Load(string dir, string? language, Action<string> warn, string? oldConfigDir = null)
    {
        var loc = new Language();
        var folder = Path.Combine(dir, "Lang");
        Directory.CreateDirectory(folder);
        if (oldConfigDir != null && Directory.Exists(Path.Combine(oldConfigDir, "Lang")))
        {
            foreach (var old in Directory.EnumerateFiles(Path.Combine(oldConfigDir, "Lang"), "*.jsonc"))
            {
                var target = Path.Combine(folder, Path.GetFileName(old));
                if (!File.Exists(target)) File.Copy(old, target);
            }
        }
        foreach (var code in new[] { "ru", "en" })
        {
            var path = Path.Combine(folder, code + ".jsonc");
            if (!File.Exists(path)) File.WriteAllText(path, ConfigFiles.Resource(code + ".jsonc"), new UTF8Encoding(false));
        }
        var original = JsonSerializer.Deserialize<Dictionary<string,string>>(ConfigFiles.Resource("ru.jsonc"), StorageConfig.Json)!;
        foreach (var item in original) loc.words[item.Key] = item.Value;
        var selected = language?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(selected) || selected.Length > 24 || selected.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
        {
            warn("Invalid language. Using ru."); selected = "ru";
        }
        foreach (string code in new[] { "ru", selected }.Distinct())
        {
            string file = Path.Combine(folder, code + ".jsonc");
            if (!File.Exists(file)) { warn("Missing language file: " + file); continue; }
            try
            {
                var entries = JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(file), StorageConfig.Json)
                    ?? throw new JsonException();
                // DLL-only upgrade from 0.1.0: supply the new label without changing
                // the existing Russian fallback for missing or invalid translations.
                if (code == "en" && !entries.ContainsKey("setup.roundClock"))
                {
                    var defaults = JsonSerializer.Deserialize<Dictionary<string,string>>(ConfigFiles.Resource("en.jsonc"), StorageConfig.Json)!;
                    loc.words["setup.roundClock"] = defaults["setup.roundClock"];
                }
                foreach (var (key, value) in entries)
                {
                    if (!original.TryGetValue(key, out var source)) continue;
                    if (string.IsNullOrWhiteSpace(value) || !Valid(source, value))
                    {
                        warn($"Invalid translation: {code}/{key}"); continue;
                    }
                    loc.words[key] = value;
                }
            }
            catch (JsonException ex) { warn($"Invalid {code}.jsonc at line {ex.LineNumber + 1}. Using Russian defaults."); }
        }
        return loc;
    }

    private static bool Valid(string source, string value)
    {
        static IEnumerable<string> Tokens(string text) => Regex.Matches(text, @"\{\d+\}").Select(m => m.Value).Order();
        return Tokens(source).SequenceEqual(Tokens(value)) && !Regex.IsMatch(Regex.Replace(value, @"\{\d+\}", ""), "[{}]");
    }

    internal static readonly (string Group, string Id, string Key)[] Labels =
    [
        ("box", "tr-menu-brand", "menu.brand"),
        ("profile", "tr-menu-title", "menu.title"),
        ("profile", "tr-menu-wins", "menu.wins"),
        ("profile", "tr-menu-losses", "menu.losses"),
        ("profile", "tr-menu-ratio", "menu.ratio"),
        ("home", "tr-menu-top", "menu.top"),
        ("home", "tr-menu-history", "menu.history"),
        ("home", "tr-menu-settings", "menu.settings"),
        ("manage", "tr-menu-admin", "menu.admin"),
        ("vs", "tr-menu-vs", "menu.vs"),
        ("prefs", "tr-prefs-auto", "prefs.auto"),
        ("prefs", "tr-prefs-autoHelp", "prefs.autoHelp"),
        ("prefs", "tr-prefs-decline", "prefs.decline"),
        ("prefs", "tr-prefs-declineHelp", "prefs.declineHelp"),
        ("prefs", "tr-prefs-remember", "prefs.remember"),
        ("prefs", "tr-prefs-rememberHelp", "prefs.rememberHelp"),
        ("prefs", "tr-prefs-tips", "prefs.tips"),
        ("prefs", "tr-prefs-tipsHelp", "prefs.tipsHelp"),
        ("admin", "tr-arena-create", "arena.create"),
        ("admin0", "tr-arena-edit", "arena.edit"),
        ("admin0", "tr-arena-busy", "arena.busy"),
        ("admin1", "tr-arena-edit-2", "arena.edit"),
        ("admin1", "tr-arena-busy-2", "arena.busy"),
        ("admin2", "tr-arena-edit-3", "arena.edit"),
        ("admin2", "tr-arena-busy-3", "arena.busy"),
        ("admin3", "tr-arena-edit-4", "arena.edit"),
        ("admin3", "tr-arena-busy-4", "arena.busy"),
        ("admin4", "tr-arena-edit-5", "arena.edit"),
        ("admin4", "tr-arena-busy-5", "arena.busy"),
        ("admin5", "tr-arena-edit-6", "arena.edit"),
        ("admin5", "tr-arena-busy-6", "arena.busy"),
        ("legend", "tr-arena-tLabel", "arena.tLabel"),
        ("legend", "tr-arena-ctLabel", "arena.ctLabel"),
        ("plan", "tr-player-t", "player.t"),
        ("plan", "tr-player-ct", "player.ct"),
        ("banner", "tr-arena-map", "arena.map"),
        ("points", "tr-arena-ct", "arena.ct"),
        ("points", "tr-arena-t", "arena.t"),
        ("pages", "tr-menu-back", "menu.back"),
        ("pages", "tr-menu-next", "menu.next"),
        ("setup", "tr-arena-map-2", "arena.map"),
        ("setup", "tr-arena-any", "arena.any"),
        ("setup", "tr-arena-random", "arena.random"),
        ("map-pages", "tr-menu-back-2", "menu.back"),
        ("map-pages", "tr-menu-next-2", "menu.next"),
        ("setup", "tr-setup-weapon", "setup.weapon"),
        ("setup", "tr-weapon-0", "weapon.0"),
        ("setup", "tr-weapon-1", "weapon.1"),
        ("setup", "tr-weapon-2", "weapon.2"),
        ("setup", "tr-weapon-3", "weapon.3"),
        ("setup", "tr-weapon-4", "weapon.4"),
        ("setup", "tr-weapon-5", "weapon.5"),
        ("setup", "tr-weapon-6", "weapon.6"),
        ("setup", "tr-weapon-7", "weapon.7"),
        ("setup", "tr-weapon-8", "weapon.8"),
        ("setup", "tr-weapon-9", "weapon.9"),
        ("setup", "tr-weapon-10", "weapon.10"),
        ("setup", "tr-weapon-11", "weapon.11"),
        ("setup", "tr-weapon-12", "weapon.12"),
        ("setup", "tr-weapon-13", "weapon.13"),
        ("setup", "tr-setup-kit", "setup.kit"),
        ("setup", "tr-kit-0", "kit.0"),
        ("setup", "tr-kit-1", "kit.1"),
        ("setup", "tr-kit-2", "kit.2"),
        ("setup", "tr-kit-3", "kit.3"),
        ("setup", "tr-kit-4", "kit.4"),
        ("setup", "tr-kit-5", "kit.5"),
        ("setup", "tr-setup-mode", "setup.mode"),
        ("setup", "tr-mode-0", "mode.0"),
        ("setup", "tr-mode-1", "mode.1"),
        ("setup", "tr-mode-2", "mode.2"),
        ("setup", "tr-mode-3", "mode.3"),
    ];
}
