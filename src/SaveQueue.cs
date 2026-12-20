namespace K4Duels;

// The game thread owns all live state. The writer only sees snapshots, with one operation at a time.
internal sealed class SaveQueue(Database db)
{
    private GameData pending = new();
    private GameData? active;
    private Task? writing;
    private long retryAt;
    internal void Player(ulong id, Profile p) => pending.Players[id] = p.Snapshot();
    internal void Map(string name, Arena[] arenas) => pending.Maps[name] = arenas.ToArray();
    internal void Match(DuelRecord match) => pending.Matches[match.Id] = match;
    internal void Prune(long cutoff) => pending.PruneBefore = cutoff;

    private void Collect(Action<string> warn)
    {
        if (writing == null) return;
        try { writing.GetAwaiter().GetResult(); }
        catch (Exception ex)
        {
            active!.Merge(pending);
            pending = active;
            retryAt = Environment.TickCount64 + 5000;
            warn(Database.Describe(ex));
        }
        finally { active = null; writing = null; }
    }

    internal void Poll(Action<string> warn)
    {
        if (writing is { IsCompleted: false }) return;
        Collect(warn);
        if (pending.Empty || Environment.TickCount64 < retryAt) return;
        var batch = active = pending;
        pending = new GameData();
        writing = Task.Run(() => db.Write(batch));
    }
    internal void Flush(Action<string> warn)
    {
        Collect(warn);
        if (pending.Empty) return;
        try { db.Write(pending); pending = new GameData(); }
        catch (Exception error)
        {
            warn(Database.Describe(error));
            // Best effort even if opening the database itself failed.
            db.Journal(pending);
        }
    }
}
