namespace K4Duels;

internal enum Stage { Invite, Configure, Review, Countdown, Fighting }
internal enum Mode { Classic, Head, OneHP, NoScope }
internal enum Kit { Full, Grenades, Helmet, Vest, Empty, Random }

internal sealed record Options(int Weapon = 0, Kit Gear = Kit.Full, Mode Mode = Mode.Classic)
{
    internal static readonly string[] Names = ["AK-47", "AWP", "USP-S", "Нож", "Deagle", "Glock-18", "M4A4", "M4A1-S", "SSG 08", "P250", "MP9", "MAC-10", "MP7", "Случайно"];
    internal static readonly string[] Items = ["ak47", "awp", "usp_silencer", "knife", "deagle", "glock", "m4a1", "m4a1_silencer", "ssg08", "p250", "mp9", "mac10", "mp7"];
    internal bool Valid => (uint)Weapon < Names.Length && Enum.IsDefined(Gear) && Enum.IsDefined(Mode)
        && Compatible(Weapon, Mode);
    internal static bool Compatible(int weapon, Mode mode) => mode switch
    {
        Mode.NoScope => weapon is 1 or 8 or 13,
        Mode.Head => weapon != 3,
        _ => true
    };
    internal Options WithWeapon(int w) => this with { Weapon = w, Mode = Compatible(w, Mode) ? Mode : Mode.Classic };
    internal static bool Headshot(bool? traceHead, bool headGroup, bool headFlag) => traceHead ?? (headGroup || headFlag);
    internal Options Resolve(Random rng)
    {
        int w = Weapon;
        if (w == Items.Length) do w = rng.Next(Items.Length); while (!Compatible(w, Mode));
        return this with { Weapon = w, Gear = Gear == Kit.Random ? (Kit)rng.Next((int)Kit.Random) : Gear };
    }
}

internal sealed record Point(float X, float Y, float Z, float Pitch, float Yaw)
{
    internal bool Valid => new[] { X, Y, Z, Pitch, Yaw }.All(float.IsFinite) && Math.Max(Math.Abs(X), Math.Max(Math.Abs(Y), Math.Abs(Z))) < 32768;
    internal double Distance(Point p) => Math.Sqrt(Math.Pow(X - p.X, 2) + Math.Pow(Y - p.Y, 2) + Math.Pow(Z - p.Z, 2));
}
internal sealed record Arena(Point? T = null, Point? CT = null, string Name = "Арена", string? Image = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Ready => T is { Valid: true } && CT is { Valid: true } && T.Distance(CT) >= 64;
    internal static readonly string[] Files = ["court", "cascade", "offset", "pulse", "gallery", "rift"];
    internal static readonly string[] Titles = ["Арена", "Каскад", "Смещение", "Импульс", "Галерея", "Разлом"];
    internal static string? ImageFor(string name)
    {
        for (var i = 0; i < Files.Length; i++)
            if (Same(name, Titles[i]) || Same(name, Files[i]) || Same(name, Files[i] + ".png")) return Files[i];
        return null;
    }
    internal string? Picture => Files.Contains(Image) ? Image : ImageFor(Name);
    internal static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    internal static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 24
        && !Same(name, "Случайно") && !name.Any(c => char.IsControl(c) || "<>{}\";".Contains(c))
        && name[0] is not ('!' or '/' or '#');
    internal static Arena? Choose(IEnumerable<Arena> arenas, string? name, Random random)
    {
        var free = arenas.Where(a => a.Ready).ToArray();
        if (free.Length == 0) return null;
        return name == null ? free[random.Next(free.Length)] : free.FirstOrDefault(a => Same(a.Name, name));
    }
    internal Point For(int team) => (team == 2 ? T : CT)!;
}

internal sealed class Flow(bool live, double now, bool practice = false)
{
    public const int Accept = 10, Setup = 15, Review = 10, Start = 3, Fight = 30;
    internal static readonly int[] XpChoices = [0, 50, 100, 200, 400, 500];
    internal int Xp { get; private set; }
    internal bool XpRestricted { get; private set; }

    // A lower population can only clear a selection, never restore it automatically.
    internal bool UpdatePopulation(int online, int minimum)
    {
        if (Stage == Stage.Fighting) return false;
        XpRestricted = online < minimum;
        if (!XpRestricted || Xp == 0) return false;
        Xp = 0;
        return true;
    }

    internal bool SelectXp(int amount)
    {
        if (Stage != Stage.Configure || !XpChoices.Contains(amount) || (practice || XpRestricted) && amount != 0) return false;
        Xp = amount;
        return true;
    }

    public bool Live => live;
    public bool UsesRoundClock => live && !practice;
    private double _startedAt;
    internal bool IsRoundFight => UsesRoundClock && Stage == Stage.Fighting;
    internal bool HoldsRestart(bool teleported) => teleported && Committed && !live;
    // Positive selects A, negative selects B. Dead players retain the higher-HP rule.
    internal int TimeoutResult(string policy, int teamA, int hpA, int hpB) => !live ? hpA.CompareTo(hpB) : (UsesRoundClock ? "CT" : policy) switch
    {
        "HP" => hpB.CompareTo(hpA),
        "DRAW" => 0,
        _ => teamA == 3 ? 1 : -1
    };
    internal int ElapsedMs(double time) => Stage != Stage.Fighting ? 0 :
        (int)Math.Round(Math.Max(0, Math.Min(time, Until) - _startedAt) * 1000);
    internal bool ScoreTimeout(bool equalHealth) => live || !equalHealth;
    public bool Practice => practice;
    private double? BotReplyAt => !practice ? null : Stage switch
    {
        Stage.Invite => Until - Accept + 0.5,
        Stage.Review => Until - Review + 2,
        _ => null
    };
    public bool BotReplyDue(double time) => time < Until && BotReplyAt is double at && time >= at;
    public int SecondsLeft(double time) => IsRoundFight ? 0 : Math.Max(0, (int)Math.Ceiling((BotReplyAt ?? Until) - time));
    public int BarSeconds => Stage == Stage.Configure ? Setup : practice ? (Stage == Stage.Invite ? 1 : 2) : Accept;
    public static bool CanPractice(bool creator, bool otherHumans) => creator && !otherHumans;
    public bool AutoReply(bool enabled) => !practice && enabled && Stage is Stage.Invite or Stage.Review;
    public bool Rated(bool scored) => scored && !practice;
    public bool ReturnGear(bool scored, int result, bool timeout = false) => Live && (timeout || !scored || result >= 0);
    public bool ProtectSurvivors(bool scored, bool timeout, bool draw) => Live && (timeout || scored && draw);
    // Without a kill, a normal elimination/target saved event can be the first notice of expiry.
    public bool RoundTimeout(int reason, bool hasVictim, bool clockExpired) =>
        IsRoundFight && !hasVictim && (reason == 12 || clockExpired && reason is 8 or 9 or 10 or 13 or 14);
    public Stage Stage { get; private set; } = Stage.Invite;
    public double Until { get; private set; } = now + Accept;
    public bool Committed => Stage >= Stage.Countdown;
    public bool Frozen => Stage is Stage.Configure or Stage.Review or Stage.Countdown;
    public bool Eligible(double time, bool ended, bool planted) => time < Until && !ended && !(Live && planted);
    public bool Next(Stage expected, bool challenger, double time)
    {
        if (Stage != expected || time >= Until || expected >= Stage.Countdown || (Stage == Stage.Configure) != challenger) return false;
        Stage++;
        Until = time + (Stage == Stage.Configure ? Setup : Stage == Stage.Review ? Review : Start);
        return true;
    }
    public bool Begin(double time)
    {
        if (Stage != Stage.Countdown || time < Until) return false;
        Stage = Stage.Fighting;
        _startedAt = time;
        // A live PvP match ends with the engine round. No independent 30-second cutoff.
        Until = UsesRoundClock ? double.PositiveInfinity : time + Fight;
        return true;
    }
    public static bool CanInvite(int a, int b, bool aliveA, bool aliveB, bool live)
    {
        if (a == 1 && b == 1) return !live && !aliveA && !aliveB;
        return b is 2 or 3 && a is 1 or 2 or 3 && a != b &&
            (live ? a != 1 && aliveA && aliveB : !aliveA && !aliveB);
    }
    // Both spectators keep their original team in Member. Only the arena assignments change.
    public static (int Host, int Guest) Teams(int guest) => guest == 2 ? (3, 2) : (2, 3);
    public static int MainWinner(bool hadBoth, bool t, bool ct, bool bomb) =>
        !hadBoth ? 0 : !ct && (t || bomb) ? 2 : ct && !t && !bomb ? 3 : 0;
    // Only confirmed, isolated pairs can play during the delay before round_prestart.
    public bool CanPlayDuringBreak(bool teleported, int reason) =>
        HoldsRestart(teleported) && reason is not (16 or 17 or 18);
    public double FightDeadline => Until + (Stage == Stage.Countdown ? Fight : 0);
    // RoundTime is an integer. Recheck at actual unfreeze to account for a late polling tick.
    public static int ExtraSeconds(double remaining, double countdown = 0) =>
        Math.Max(0, (int)Math.Ceiling(countdown + Fight - remaining));
}

// Save real round payouts without keeping kill rewards from the temporary arena.
// round_end can be dispatched before or after CS2 changes the account.
internal struct ArenaCash(int original)
{
    internal int Balance { get; private set; } = original;
    private int _arenaBonus;
    private bool _paid, _closed;

    internal void OnDeath(int current)
    {
        if (_paid) _closed = true; // do not recapture an arena kill in the following frame
        else _arenaBonus = Math.Max(0, current - Balance);
    }

    internal void OnRoundEnd(int current)
    {
        if (_closed) return;
        Balance = Math.Max(0, current - _arenaBonus);
        _paid = true;
    }
}

// Only an explicit TerminateRound request can need a point. Both scores must still match.
internal sealed class RoundCredit(int winner, int reason, int round, int t, int ct)
{
    internal int Winner => winner;
    private bool _confirmed, _consumed;
    internal bool Confirm(int team, int cause) =>
        _confirmed = team == winner && cause == reason && winner is 2 or 3;

    internal bool TrySettle(int currentRound, int currentT, int currentCt)
    {
        if (!_confirmed || _consumed) return false;
        _consumed = true;
        return currentRound == round && t == currentT && ct == currentCt;
    }
}

// Round events and damage callbacks can run between two duel updates.
internal sealed class RoundWindow
{
    private readonly HashSet<uint> _protected = [];
    // Never use temporary arena bodies as evidence that the map had two playing teams.
    internal bool HasArena { get; set; }
    internal bool HadBothTeams { get; private set; }
    internal bool ArenaOnlySide => HasArena && !HadBothTeams;
    internal bool BlockElimination(bool removing, bool timeExpired) =>
        HasArena && !timeExpired && (removing || !HadBothTeams);
    internal bool BlockArenaEnd(int reason, bool removing, bool timeExpired) =>
        reason is 8 or 9 or 10 && BlockElimination(removing, timeExpired);
    internal void ObserveMap(bool t, bool ct) => HadBothTeams |= t && ct;
    internal void Reset()
    {
        HasArena = HadBothTeams = false;
        _protected.Clear();
    }
    internal void Protect(uint pawn) => _protected.Add(pawn);
    internal bool AnyProtected => _protected.Count != 0;
    internal bool Protected(uint pawn) => _protected.Contains(pawn);
}

// A pair is prompted at most once in a round, including after a cancelled invitation.
internal sealed class KnifePrompt
{
    internal const int Duration = 5;
    private readonly HashSet<(uint, uint)> _seen = [];
    private (uint, uint)? _active;
    private double _until;
    internal void Reset() { _seen.Clear(); Hide(); }
    internal void Hide() => _active = null;
    internal int Remaining(uint a, uint b, double now)
    {
        var pair = a < b ? (a, b) : (b, a);
        if (_seen.Add(pair)) { _active = pair; _until = now + Duration; }
        return _active == pair ? Math.Max(0, (int)Math.Ceiling((_until - now) * 10)) : 0;
    }
}

// One window for the whole server. Additional arenas share the original value.
internal sealed class RestartWindow(float original)
{
    internal float Original { get; } = original;
    internal float Extended => Original + Flow.Fight;
    internal double? EndedAt { get; private set; }
    internal void RoundEnded(double now) => EndedAt ??= now;
    internal float? Deadline(double now, double? lastFight)
    {
        if (EndedAt is not double ended) return null;
        // Keep the normal break, plus only the unused fight time that is actually needed.
        return (float)Math.Max(ended + Original, (lastFight ?? now) + 0.25);
    }
}

internal sealed class Hits
{
    private double last;
    public int Count { get; private set; }
    public bool Add(bool wall, double now)
    {
        Count = wall ? (now - last > 1.6 ? 1 : Count + 1) : 0;
        last = now;
        if (Count < 5) return false;
        Count = 0;
        return true;
    }
}

internal sealed class Profile
{
    public string Name { get; set; } = "";
    public int Wins { get; set; }
    public int Losses { get; set; }
    private bool _accept, _decline;
    public bool AlwaysAccept { get => _accept; set { _accept = value; if (value) _decline = false; } }
    public bool AlwaysDecline { get => _decline; set { _decline = value; if (value) _accept = false; } }
    public string? LastArena { get; set; }
    public bool Remember { get; set; } = true;
    public bool Tips { get; set; } = true;
    public Options Last { get; set; } = new();
    [System.Text.Json.Serialization.JsonPropertyName("History")]
    public List<string> LegacyHistory { get; set; } = [];
    public int PendingXp { get; set; }
    public int HeldXp { get; set; }
    internal void AddPendingXp(int amount)
    {
        if (amount <= 0) return;
        PendingXp = (int)Math.Min((long)PendingXp + amount, int.MaxValue);
    }
    internal Profile Snapshot() => new()
    {
        Name = Name, Wins = Wins, Losses = Losses, AlwaysAccept = AlwaysAccept, LastArena = LastArena,
        AlwaysDecline = AlwaysDecline, Remember = Remember, Tips = Tips, Last = Last, LegacyHistory = [.. LegacyHistory],
        PendingXp = PendingXp, HeldXp = HeldXp
    };
    internal void Record(int result)
    {
        if (result > 0) Wins++; else if (result < 0) Losses++;
    }
}
