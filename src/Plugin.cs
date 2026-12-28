using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Utils;
using CounterStrikeSharp.API.Modules.Timers;
using Microsoft.Extensions.Logging;
using Timer = CounterStrikeSharp.API.Modules.Timers.Timer;

namespace K4Duels;

internal sealed class Member(CCSPlayerController p, int team)
{
    internal readonly int Slot = p.Slot, Original = p.TeamNum, Team = team;
    internal readonly ulong Id = p.SteamID;
    internal readonly bool Bot = p.IsBot;
    private readonly uint _handle = p.EntityHandle.Raw;
    internal readonly string Name = Plugin.Safe(p.PlayerName);
    private readonly int? _user = p.UserId;
    internal CCSPlayerController? Player => Utilities.GetPlayerFromSlot(Slot) is { IsValid: true } c
        && c.EntityHandle.Raw == _handle && c.UserId == _user
        && (Bot ? Plugin.BotPlayer(c) : Plugin.Human(c) && c.SteamID == Id) ? c : null;
    internal bool Locked, WasFrozen, Temporary;
    internal bool Warped, RetriedSpawn;
    internal MoveType_t Move, Actual;
    internal int Score, Deaths, Kills, Damage, Headshots;
    internal ArenaCash Cash;
    internal uint PawnHandle;
    internal Loadout? BeforeDuel;
    internal bool GearChanged;
    internal bool? PickupBlocked;
}

internal sealed class Match(CCSPlayerController a, CCSPlayerController b, bool live, string? choice, Options terms)
{
    internal readonly Member[] Sides = [new(a, Flow.Teams(b.TeamNum).Host), new(b, Flow.Teams(b.TeamNum).Guest)];
    internal Member A => Sides[0];
    internal Member B => Sides[1];
    internal Member? Find(int slot) => A.Slot == slot ? A : B.Slot == slot ? B : null;
    internal Member Other(Member m) => m == A ? B : A;
    internal readonly Flow Flow = new(live, Server.CurrentTime, b.IsBot);
    internal string? Choice = choice;
    internal Arena? Reserved;
    internal Arena Arena => Reserved ?? throw new InvalidOperationException("No arena reserved");
    internal int MapPage;
    internal bool ChooseAgain;
    internal string Notice = "";
    internal Stage? Shown;
    internal Options Terms = terms;
    internal int? PreviousClock;
    internal int ExtendedClock;
    internal bool Preparing, Equipped, Teleported, TimeoutRequested;
    internal bool HoldsRestart => Flow.HoldsRestart(Teleported);
    internal bool StakeChecked, StakeReserved;
    internal readonly List<CHandle<CBasePlayerWeapon>> Issued = [];
    internal double ReadyAt;
    internal int LastSecond = -1;
    internal Member? Victim;
    internal double? KilledAt;
}

[MinimumApiVersion(381)]
public sealed partial class Plugin : BasePlugin
{
    public override string ModuleName => "K4System - Duels";
    public override string ModuleVersion => typeof(Plugin).Assembly.GetName().Version!.ToString(3);
    public override string ModuleAuthor => "Rimmer";
    private readonly HashSet<Match> _matches = [];
    private Match? MatchOf(int slot)
    {
        foreach (var match in _matches) if (match.Find(slot) != null) return match;
        return null;
    }
    private readonly Dictionary<int, Hits> _hits = [];
    private readonly Dictionary<ulong, double> _cooldown = [];
    private bool _ended, _bomb, _cleaning;
    private readonly RoundWindow _round = new();
    private double _poll;
    private readonly WarmUp _warmUp = new();
    private static double Now => Server.CurrentTime;
    // The entity stays the same for the whole map: search the list of all entities only when it is gone.
    private static CCSGameRulesProxy? _proxy;
    private static CCSGameRulesProxy? Proxy => _proxy is { IsValid: true } ? _proxy : _proxy =
        Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules").FirstOrDefault();
    private static CCSGameRules? Rules => Proxy?.GameRules;
    // The players of Utilities.GetPlayers(), but a search that ends early does not ask the game for the other slots.
    private static IEnumerable<CCSPlayerController> Players()
    {
        int max = Server.MaxPlayers;
        for (int slot = 0; slot < max; slot++)
            if (Utilities.GetPlayerFromSlot(slot) is { IsValid: true, Connected: PlayerConnectedState.Connected } p) yield return p;
    }
    internal static bool Human(CCSPlayerController? p) => p is { IsValid: true, IsBot: false, IsHLTV: false, SteamID: > 0, Connected: PlayerConnectedState.Connected };
    private static bool Alive(CCSPlayerController p) => p.PawnIsAlive && p.PlayerPawn.Value is { IsValid: true, LifeState: 0, Health: > 0 };
    internal static string Safe(string name) => string.Concat(name.EnumerateRunes().Where(r => !System.Text.Rune.IsControl(r)).Take(22))
        .Replace('<', '‹').Replace('>', '›').Replace('{', '(').Replace('}', ')');
    private void Tell(CCSPlayerController? p, string what)
    {
        if (Human(p)) p!.PrintToChat($" \x04{L("chat.prefix")}\x01 {what}");
    }

    public override void Load(bool hotReload)
    {
        StartStorage();
        _warmUp.Start();
        AddCommand("css_d", L("menu.title"), Open);
        AddCommand("css_duels", L("menu.title"), Open);
        AddCommand("css_dueladmin", L("menu.admin"), Admin);
        AddCommand("css_dadmin", L("menu.admin"), Admin);
        Listen("say", ArenaChat);
        Listen("say_team", ArenaChat);
        AddCommand("css_dbot", L("chat.test"), Practice);
        AddCommand("css_dy", L("chat.reply"), (p, _) => Answer(p, false));
        AddCommand("css_dn", L("chat.decline"), (p, _) => Answer(p, true));
        RegisterListener<Listeners.OnMapStart>(_ =>
        {
            _proxy = null;
            ResetRestart();
            ResetIndicators();
            _drafts.Clear(); _practiceRequest = null;
            _hud = null; _views.Clear(); _seen.Clear(); _clicks.Clear(); _cooldown.Clear(); _hits.Clear(); _ended = _bomb = false; _poll = 0;
            _nextRewards = _nextK4Warning = 0;
        });
        RegisterListener<Listeners.OnMapEnd>(() => { ResetRound(); _proxy = null; _drafts.Clear(); _hud = null; _views.Clear(); });
        RegisterListener<Listeners.OnClientDisconnect>(Disconnected);
        RegisterListener<Listeners.OnClientPutInServer>(Scrub);
        RegisterListener<Listeners.OnCustomHudClicked>(Clicked);
        RegisterListener<Listeners.OnPlayerTakeDamagePre>(Damage);
        RegisterEventHandler<EventPlayerBlind>(Blind, HookMode.Pre);
        RegisterEventHandler<EventPlayerHurt>((e, _) =>
        {
            if (NoDuel && _silent.Count == 0 || e.Userid is not { IsValid: true } p || !_silent.Contains(p.Slot) && !Temporary(p)) return HookResult.Continue;
            e.Set("userid", -1); e.Set("attacker", -1);
            return HookResult.Stop;
        }, HookMode.Pre);
        RegisterEventHandler<EventGrenadeThrown>((e, _) =>
        {
            if (Temporary(e.Userid)) e.Set("userid", -1);
            return HookResult.Continue;
        }, HookMode.Pre);
        RegisterListener<Listeners.OnTick>(Tick);
        HookRoundGuards();
        RegisterEventHandler<EventRoundPrestart>((_, _) => { ResetRound(beforeRestart: true, keepResults: true); return HookResult.Continue; }, HookMode.Pre);
        RegisterEventHandler<EventRoundStart>((_, _) =>
        {
            ResetRound(keepResults: true);
            _ended = false; _bomb = false; _poll = 0;
            return HookResult.Continue;
        });
        RegisterEventHandler<EventRoundFreezeEnd>((_, _) =>
        {
            // Count the actual teams after CS2 has finished assigning bots.
            if (!_ended) ObserveMapPlayers();
            return HookResult.Continue;
        }, HookMode.Pre);
        RegisterEventHandler<EventRoundEnd>((e, _) =>
        {
            _ended = true;
            ConfirmRoundCredit(e);
            HideTips();
            _protectedBreak = _restart != null;
            _restart?.RoundEnded(Now);
            foreach (var m in _matches.ToArray())
            {
                if (m.Flow.CanPlayDuringBreak(m.Teleported, e.Reason))
                {
                    CaptureRoundAward(m);
                    // Some game modes pay out immediately after firing round_end.
                    Server.NextFrame(() => { if (_matches.Contains(m)) CaptureRoundAward(m); });
                    continue;
                }
                bool timeout = m.Flow.RoundTimeout(e.Reason, m.Victim != null, Rules is { } rules && TimeExpired(rules));
                Member? winner = null;
                if (m.Flow.Live && m.Flow.Stage == Stage.Fighting)
                {
                    if (m.Victim != null) winner = m.Other(m.Victim);
                    else if (timeout || e.Reason is 8 or 9)
                        winner = m.Sides.FirstOrDefault(x => x.Team == e.Winner);
                }
                Finish(m, winner, L("chat.roundOver"), winner != null, timeout: timeout);
            }
            _hits.Clear();
            return HookResult.Continue;
        }, HookMode.Pre);
        RegisterEventHandler<EventBombPlanted>((_, _) =>
        {
            _bomb = true; _hits.Clear(); HideTips();
            foreach (var m in _matches.Where(x => x.Flow.Live).ToArray()) Finish(m, null, L("chat.bomb"));
            return HookResult.Continue;
        }, HookMode.Pre);
        RegisterEventHandler<EventPlayerDeath>(Death, HookMode.Pre);
        RegisterEventHandler<EventPlayerTeam>((e, _) =>
        {
            if (_cleaning || e.Userid is not { } p || !p.IsValid || e.Team == e.Oldteam) return HookResult.Continue;
            _hits.Remove(p.Slot);
            if (MatchOf(p.Slot) is { } m && m.Find(p.Slot) is { } side)
            {
                if (!m.Preparing && !e.Disconnect && e.Team != (m.Flow.Committed ? side.Team : side.Original))
                    Finish(m, m.Flow.Committed ? m.Other(side) : null, L("chat.team"), m.Flow.Committed);
            }
            else Close(p, keepResult: true);
            return HookResult.Continue;
        });
        RegisterEventHandler<EventPlayerSpawn>((e, _) =>
        {
            if (!_cleaning && Human(e.Userid) && MatchOf(e.Userid!.Slot) == null) Close(e.Userid!, keepResult: true);
            return HookResult.Continue;
        });
        RegisterEventHandler<EventWeaponFire>(Shot, HookMode.Pre);
        foreach (var cmd in new[] { "buy", "autobuy", "rebuy", "drop", "jointeam", "kill", "explode" })
            Listen(cmd, Block);
        if (hotReload) Server.NextFrame(() => { _bomb = Rules?.BombPlanted == true; });
    }
    public override void Unload(bool hotReload)
    {
        _warmUp.Stop();
        UnhookRoundGuards();
        ResetRound();
        if (_hud is { IsValid: true }) _hud.Remove();
        _hud = null;
        foreach (var timer in _delays.Keys.ToArray()) { timer.Kill(); Forget(timer); }
        StopStorage();
    }

    // CSS never forgets a finished one-time timer and its callback, with the player and the screen it was made for.
    private readonly Dictionary<Timer, int> _delays = [];
    private void Delay(float seconds, Action action)
    {
        Timer timer = null!;
        Action run = () => { Forget(timer); action(); };
        timer = AddTimer(seconds, run);
        _delays[timer] = FunctionReference.Create(run).Identifier;
    }
    private void Forget(Timer timer)
    {
        Timers.Remove(timer);
        if (_delays.Remove(timer, out int callback)) FunctionReference.Remove(callback);
    }

    // CSS keeps one listener per handler, so a handler used for two commands stayed active after an unload.
    // Every call passes a new delegate, and its Invoke is a handler of its own.
    private void Listen(string command, CommandInfo.CommandListenerCallback handler) =>
        AddCommandListener(command, handler.Invoke, HookMode.Pre);

    private HookResult Block(CCSPlayerController? p, CommandInfo info) =>
        p is { IsValid: true } && !_cleaning && (_parked.ContainsKey(p.Slot) ||
            MatchOf(p.Slot) is { } m && m.Flow.Stage != Stage.Invite ||
            _round.AnyProtected && _round.Protected(p.PlayerPawn.Raw) && info.GetArg(0) is "kill" or "explode") ? HookResult.Handled : HookResult.Continue;

    private void ResetRound(bool beforeRestart = false, bool keepResults = false)
    {
        _pendingCredit = null;
        _ended = true;
        try
        {
            foreach (var m in _matches.ToArray()) Finish(m, null, L("chat.cancelled"));
        }
        finally { ResetRestart(beforeRestart); }
        ResetIndicators();
        foreach (var p in Utilities.GetPlayers()) if (Human(p)) Close(p, keepResult: keepResults);
        _hits.Clear();
    }
    private void Disconnected(int slot)
    {
        HideTip(slot);
        _parked.Remove(slot);
        WatchParked();
        if (_practiceRequest?.Owner.Slot == slot) _practiceRequest = null;
        _hits.Remove(slot);
        _drafts.Remove(slot);
        if (MatchOf(slot) is { } m && m.Find(slot) is { } side)
        {
            bool forfeit = m.Flow.Committed && m.Other(side).Player != null;
            Finish(m, forfeit ? m.Other(side) : null, L("chat.left"), forfeit, slot);
        }
        _views.Remove(slot);
    }

    private static bool MenuAllowed(CCSPlayerController p) => p.TeamNum == 1 || p.TeamNum is 2 or 3 && !Alive(p);
    private static bool IsDuelist(CCSPlayerController p) => p.IsValid && !p.IsHLTV && p.TeamNum is 2 or 3 && Alive(p);
    private CCSPlayerController? LastEnemy(CCSPlayerController p)
    {
        var all = Players().Where(x => IsDuelist(x) && !Temporary(x)).Take(3).ToArray();
        if (all.Length != 2 || !all.Any(x => x.Slot == p.Slot)) return null;
        return all.FirstOrDefault(x => x.TeamNum != p.TeamNum && (Human(x) || BotPlayer(x) && SoloCreator(p)));
    }
    private bool RoundOK(bool live, bool practice = false)
    {
        var g = Rules;
        if (_ended || g == null || g.RoundWinStatus != 0 || g.FreezePeriod) return false;
        if (live && (_bomb || g.BombPlanted || g.WarmupPeriod && !practice)) return false;
        return g.BombPlanted || g.WarmupPeriod || g.RoundTime <= 0 || g.RoundStartTime + g.RoundTime > Now;
    }
    private bool Pair(CCSPlayerController a, CCSPlayerController b, bool live) =>
        Human(a) && a.Slot != b.Slot && (Human(b) && a.SteamID != b.SteamID || BotPlayer(b) && SoloCreator(a))
        && Flow.CanInvite(a.TeamNum, b.TeamNum, Alive(a), Alive(b), live)
        && (!live || LastEnemy(a)?.Slot == b.Slot);
    private bool Allowed(Match m) => m.A.Player is { } a && m.B.Player is { } b && a.TeamNum == m.A.Original && b.TeamNum == m.B.Original &&
        RoundOK(m.Flow.Live, m.Flow.Practice) && Pair(a, b, m.Flow.Live);
    private string? Restriction(CCSPlayerController p)
    {
        if (MatchOf(p.Slot) != null) return L("error.busy");
        if (!MenuAllowed(p)) return Alive(p)
            ? L("error.alive")
            : L("error.team");
        if (!Arenas.Any(a => a.Ready)) return L("error.noArena");
        if (!Free.Any()) return L("error.full");
        if (!RoundOK(false)) return L("error.round");
        int wait = (int)Math.Ceiling(_cooldown.GetValueOrDefault(p.SteamID) - Now);
        if (wait > 0 && !SoloCreator(p)) return L("error.cooldown", wait);
        return null;
    }

    private void Open(CCSPlayerController? p, CommandInfo _)
    {
        if (!Human(p) || !ReadyForPlay(p!)) return;
        if (_drafts.TryGetValue(p!.Slot, out var draft)) draft.NameUntil = 0;
        var owner = p!.SteamID;
        Delay(.2f, () =>
        {
            if (!Human(p) || p.SteamID != owner) return;
            if (MatchOf(p.Slot)?.Flow.Committed == true) return;
            Home(p);
        });
    }
    private void Admin(CCSPlayerController? p, CommandInfo _)
    {
        if (!Human(p) || !ReadyForPlay(p!)) return;
        if (!Creator(p!)) { Tell(p, L("error.creator")); return; }
        var owner = p!.SteamID;
        Delay(.2f, () =>
        {
            if (!Human(p) || p.SteamID != owner || !Creator(p)) return;
            if (MatchOf(p.Slot) != null) { Tell(p, L("error.finish")); return; }
            if (_drafts.TryGetValue(p.Slot, out var draft)) Edit(p, draft);
            else AdminList(p);
        });
    }
    private void Answer(CCSPlayerController? p, bool decline)
    {
        if (decline && Human(p) && MatchOf(p!.Slot) == null && _practiceRequest == null && _drafts.Remove(p.Slot))
        {
            Close(p); Tell(p, L("chat.stopEdit")); return;
        }
        if (decline && Human(p) && _practiceRequest?.Owner.Id == p!.SteamID)
        {
            _practiceRequest = null;
            Tell(p, L("bot.stop"));
            return;
        }
        if (!Human(p) || MatchOf(p!.Slot) is not { } m || m.Flow.Committed) return;
        var stage = m.Flow.Stage;
        Delay(.15f, () =>
        {
            if (!_matches.Contains(m) || m.Flow.Committed || !Human(p) || m.Find(p.Slot)?.Id != p.SteamID) return;
            if (decline) Finish(m, null, L("chat.cancelled"));
            else if (m.B.Slot == p.Slot && stage == m.Flow.Stage && stage is Stage.Invite or Stage.Review)
                AdvanceSafe(m, p, stage);
        });
    }

    private void AdvanceSafe(Match m, CCSPlayerController p, Stage stage)
    {
        try { Advance(m, p, stage); }
        catch (Exception e) { Logger.LogError(e, "Duel transition"); Finish(m, null, L("error.technical")); }
    }

    private void Invite(CCSPlayerController a, CCSPlayerController b, bool live)
    {
        void Deny(string text) { if (live) Tell(a, text); else Home(a, text); }
        if (MatchOf(a.Slot) != null || MatchOf(b.Slot) != null) { Deny(L("error.otherBusy")); return; }
        if (!Free.Any()) { Deny(L("error.noneFree")); return; }
        if (!RoundOK(live, b.IsBot) || !Pair(a, b, live)) { Deny(L("error.unavailable")); return; }
        _practiceRequest = null;
        if (!b.IsBot)
        {
            if (Data(b).AlwaysDecline) { Deny(L("chat.declined", Safe(b.PlayerName))); return; }
            int delay = (int)Math.Ceiling(_cooldown.GetValueOrDefault(a.SteamID) - Now);
            if (delay > 0) { Deny(L("error.cooldown", delay)); return; }
            _cooldown[a.SteamID] = Now + Math.Clamp(_settings.InviteCooldown, 0, 300);
        }
        _hits.Remove(a.Slot); _hits.Remove(b.Slot);
        if (live) HideTips();
        foreach (var slot in new[] { a.Slot, b.Slot })
            if (_drafts.TryGetValue(slot, out var draft)) draft.NameUntil = 0;
        var profile = Data(a);
        var opts = profile.Remember && profile.Last is { Valid: true } ? profile.Last : new Options();
        var choice = profile.Remember ? Free.FirstOrDefault(x => Arena.Same(x.Name, profile.LastArena))?.Name : null;
        var m = new Match(a, b, live, choice, opts);
        _matches.Add(m);
        try
        {
            m.MapPage = Math.Max(0, Array.FindIndex(Arenas, x => x.Name == choice)) / 6;
            if (!b.IsBot && m.Flow.AutoReply(Data(b).AlwaysAccept))
            {
                Tell(b, L("chat.autoInvite", m.A.Name));
                Advance(m, b, Stage.Invite);
            }
            else
            {
                Tell(b, L("chat.inviteMenu", m.A.Name));
                DrawMatch(m);
            }
        }
        catch (Exception e) { Logger.LogError(e, "Open invitation"); Finish(m, null, L("error.panorama")); }
    }

    private string? ApplyXpMinimum(Match m)
    {
        if (m.Flow.Practice || m.StakeChecked) return null;
        int online = Players().Count(Human);
        bool reset = m.Flow.UpdatePopulation(online, _settings.MinPlayers);
        if (!m.Flow.XpRestricted) return null;
        var message = L("setup.minPlayersXp", online, _settings.MinPlayers);
        if (reset)
            foreach (var side in m.Sides) Tell(side.Player, message);
        return message;
    }

    private void Advance(Match m, CCSPlayerController who, Stage expected)
    {
        if (!_matches.Contains(m) || m.Flow.Stage != expected || m.Flow.Committed) return;
        bool first = who.Slot == m.A.Slot;
        if ((expected == Stage.Configure) != first || (first ? m.A : m.B).Player?.EntityHandle.Raw != who.EntityHandle.Raw) return;
        if (!m.Flow.Eligible(Now, _ended, _bomb) || !Allowed(m)) { Finish(m, null, L("error.conditions")); return; }
        if (m.B.Player is { IsBot: false } guest && Data(guest).AlwaysDecline)
        {
            Finish(m, null, L("chat.declined", m.B.Name));
            return;
        }
        if (m.Flow.Xp > 0) ApplyXpMinimum(m);
        if (expected == Stage.Configure)
        {
            if (m.Flow.Xp > 0 && StakeLimit(m) is int limit && m.Flow.Xp > limit)
            {
                m.Flow.SelectXp(0);
                m.Notice = L("error.stakeLow");
                DrawMatch(m);
                return;
            }
            m.Reserved = m.ChooseAgain ? null : Arena.Choose(Free, m.Choice, Random.Shared);
            if (m.Reserved == null)
            {
                m.Choice = null;
                m.ChooseAgain = true;
                m.Notice = L("arena.taken");
                DrawMatch(m);
                return;
            }
        }
        if (!m.Flow.Next(expected, first, Now))
        {
            Finish(m, null, L("chat.timeout")); return;
        }
        if (expected == Stage.Invite && m.Flow.Live) foreach (var side in m.Sides) Freeze(side, true);
        if (expected == Stage.Configure && !m.Flow.Practice)
        {
            var profile = Data(who);
            if (profile.Remember) { profile.Last = m.Terms; profile.LastArena = m.Choice; SavePlayers(m.A.Id); }
        }
        if (expected == Stage.Configure)
        {
            m.Terms = m.Terms.Resolve(Random.Shared);
            RefreshArenas();
            if (m.B.Player is { IsBot: false } b && m.Flow.AutoReply(Data(b).AlwaysAccept))
            {
                Tell(b, L("chat.autoReview", m.Arena.Name));
                Advance(m, b, Stage.Review);
                return;
            }
        }
        if (expected == Stage.Review)
        {
            Prepare(m);
        }
        if (_matches.Contains(m)) DrawMatch(m);
    }

    private void Tick()
    {
        if (Now < _poll) return;
        _poll = Now + .08;
        try
        {
            PollStorage();
            RefreshViews();
            if (_practiceRequest != null) PollPractice();
            PollIndicators();
        }
        catch (Exception e) { Logger.LogError(e, "Duel maintenance failed"); }
        try { PollRewards(); }
        catch (Exception e) { Logger.LogError(e, "Duel reward payout failed"); }
        try { PollRestart(); }
        catch (Exception e) { Logger.LogError(e, "Duel round timing failed"); }
        if (_matches.Count == 0) return;
        foreach (var m in _matches.ToArray())
        {
            if (!_matches.Contains(m)) continue;
            try { TickMatch(m); }
            catch (Exception e)
            {
                Logger.LogError(e, "Duel update failed");
                Finish(m, null, L("error.technical"));
            }
        }
    }

    private void TickMatch(Match m)
    {
        var flow = m.Flow;
        if (!flow.Committed)
        {
            if (!flow.Eligible(Now, _ended, _bomb) || !Allowed(m)) { Finish(m, null, Now >= flow.Until ? L("chat.expired") : L("chat.cancelled")); return; }
            if (flow.BotReplyDue(Now) && m.B.Player is { IsBot: true } bot)
            {
                Advance(m, bot, flow.Stage);
                return;
            }
            if (flow.Frozen && flow.Live) foreach (var x in m.Sides) Freeze(x, true);
        }
        else if (!Play(m)) return;
        if (_matches.Contains(m) && m.LastSecond != flow.SecondsLeft(Now)) DrawMatch(m);
    }

    private void Finish(Match m, Member? winner, string reason, bool scored = false, int leaving = -1,
        bool expiredWithoutResult = false, bool timeout = false)
    {
        if (!_matches.Remove(m)) return;
        if (m.Flow.ProtectSurvivors(scored, timeout, winner == null) && Rules?.WarmupPeriod == false)
            foreach (var side in m.Sides) _round.Protect(side.PawnHandle);
        _cleaning = true;
        try
        {
            if (m.Flow.Stage == Stage.Fighting)
                AnnounceResult(m, winner, scored, reason);
            if (scored || expiredWithoutResult)
                RememberMatch(m, !scored ? null : winner == null ? 0 : winner == m.A ? 1 : -1);
            try { SettleStake(m, winner, scored); }
            catch (Exception e) { Logger.LogError(e, "Duel stake settlement failed"); }
            foreach (var x in m.Sides)
            {
                int result = winner == null ? 0 : x == winner ? 1 : -1;
                if (m.Flow.Rated(scored)) Data(x.Id, x.Name).Record(result);
                if (x.Slot == leaving || x.Player is not { } p) continue;
                try { Freeze(x, false); } catch (Exception e) { Logger.LogError(e, "Unfreeze {Id}", x.Id); }
                if (!x.Bot)
                    try { Close(p); } catch (Exception e) { Logger.LogError(e, "Release HUD {Id}", x.Id); }
                try
                {
                    if (x.PickupBlocked is bool blocked && p.PlayerPawn.Value is { IsValid: true, WeaponServices: { } ws } pawn &&
                        pawn.EntityHandle.Raw == x.PawnHandle) ws.PreventWeaponPickup = blocked;
                    if (x.Temporary) Restore(x, p, park: _protectedBreak && !expiredWithoutResult);
                    else if (x.GearChanged) RestoreLive(x, p, m.Flow.ReturnGear(scored, result, timeout), !scored && !_ended);
                    if (x.Bot) continue;
                    if (m.Flow.Stage != Stage.Fighting)
                        Tell(p, scored && winner != null ? L("chat.winner", winner.Name) : reason);
                    if (scored || expiredWithoutResult) Result(p, m, scored ? result : null);
                }
                catch (Exception e) { Logger.LogError(e, "Cleanup {Id}", x.Id); }
            }
            if (!m.Flow.Practice) SavePlayers(m.A.Id, m.B.Id);
        }
        finally
        {
            _cleaning = false;
            if (m.HoldsRestart) ReleaseRestart();
            if (!scored) RestoreClock(m);
            RemoveDropped(m);
            _nextIndicators = 0;
            if (!_ended && m.Reserved != null) RefreshArenas();
        }
    }
}
