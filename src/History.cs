using System.Globalization;

namespace K4Duels;

// Outcome is relative to player 1. Null means a completed fight without a scored result.
internal sealed record DuelRecord(string Id, long RecordedAt, ulong Player1, ulong Player2, string Name1, string Name2,
    string Map, string Arena, Options Terms, int DurationMs, int Stake, bool Live, int? Outcome, bool Practice,
    string? Legacy = null)
{
    internal string Date => Legacy != null ? "—" : DateTimeOffset.FromUnixTimeMilliseconds(RecordedAt)
        .ToLocalTime().ToString("dd.MM.yyyy  HH:mm", CultureInfo.InvariantCulture);
    internal int Delta(ulong id) => (Outcome ?? 0) * Stake * (id == Player1 ? 1 : -1);
    internal string Pair => $"{Name1}  VS  {Name2}";

    internal static DuelRecord Import(ulong player, string name, int position, string line, long importedAt)
    {
        // Old rows have no date or opponent ID. The import time only controls retention.
        var parts = line.Split("  ·  ", StringSplitOptions.None);
        string rival = parts.Length >= 3 ? string.Join("  ·  ", parts[..^2]) : line;
        int weapon = parts.Length >= 3 ? Array.IndexOf(Options.Names, parts[^2]) : -1;
        int? outcome = parts[^1] switch { "Победа" => 1, "Поражение" => -1, "Ничья" => 0, _ => null };
        return new($"legacy-{player}-{position}", importedAt - position, player, 0, name, rival,
            "", "", new(weapon), 0, 0, false, outcome, false, line);
    }
}

internal sealed class DuelHistory
{
    internal const int PageSize = 64;
    internal static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    internal static long Cutoff(long now, int days) => now - days * 86_400_000L;
    private readonly Dictionary<ulong, LinkedList<DuelRecord>> _byPlayer = [];

    // Load in chronological order. A match is shared by both players.
    internal void Add(DuelRecord entry)
    {
        AddFor(entry.Player1);
        if (entry.Player2 != 0 && entry.Player2 != entry.Player1) AddFor(entry.Player2);
        void AddFor(ulong id)
        {
            if (!_byPlayer.TryGetValue(id, out var list)) _byPlayer[id] = list = new();
            var node = list.First;
            while (node != null && node.Value.RecordedAt > entry.RecordedAt) node = node.Next;
            if (node == null) list.AddLast(entry);
            else list.AddBefore(node, entry);
        }
    }

    internal bool Prune(long cutoff)
    {
        bool changed = false;
        foreach (var (id, list) in _byPlayer)
        {
            while (list.Last is { } last && last.Value.RecordedAt < cutoff)
            {
                list.RemoveLast();
                changed = true;
            }
            if (list.Count == 0) _byPlayer.Remove(id);
        }
        return changed;
    }

    internal (int Page, int Pages, DuelRecord[] Rows) Read(ulong id, int requested, long cutoff)
    {
        if (!_byPlayer.TryGetValue(id, out var list)) return (0, 0, []);
        int count = list.Count;
        for (var node = list.Last; node != null && node.Value.RecordedAt < cutoff; node = node.Previous) count--;
        int pages = (count + PageSize - 1) / PageSize;
        int page = Math.Clamp(requested, 0, Math.Max(0, pages - 1));
        return (page, pages, list.Take(count).Skip(page * PageSize).Take(PageSize).ToArray());
    }
}
