using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace K4Duels;

public sealed partial class Plugin
{
    private RestartWindow? _restart;
    private const string DelayName = "mp_round_restart_delay";
    private readonly Dictionary<int, Member> _parked = [];
    private bool _protectedBreak, _mainResolved;
    private float? _releaseAt;

    private static float RestartDelay
    {
        get
        {
            var value = ConVar<float>.Find(DelayName)?.ValueAsString;
            if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ||
                !float.IsFinite(seconds) || seconds < 0)
                throw new InvalidOperationException("Invalid mp_round_restart_delay");
            return seconds;
        }
        set
        {
            var cvar = ConVar<float>.Find(DelayName) ?? throw new InvalidOperationException("Missing mp_round_restart_delay");
            cvar.ValueAsString = value.ToString("R", CultureInfo.InvariantCulture);
        }
    }

    private void StartRestart(Match m)
    {
        if (m.Teleported || !_matches.Contains(m)) return;
        if (m.Flow.Live)
        {
            m.Teleported = true;
            return;
        }
        if (_restart == null)
        {
            _restart = new RestartWindow(RestartDelay);
            RestartDelay = _restart.Extended;
        }
        m.Teleported = true;
    }

    private void ReleaseRestart()
    {
        if (_restart == null || _matches.Any(other => other.HoldsRestart)) return;
        try
        {
            RestartDelay = _restart.Original;
            _releaseAt = _restart.Deadline(Now, null);
            _restart = null;
        }
        catch (Exception ex) { Logger.LogError(ex, "Cannot restore {Name}", DelayName); }
    }

    private void ResetRestart(bool beforeRestart = false)
    {
        ReleaseRestart();
        _round.Reset();
        _loggedBlockedEnd = _loggedScoreGuard = false;
        _protectedBreak = _mainResolved = false;
        _releaseAt = null;
        foreach (var member in _parked.Values)
        {
            try
            {
                // Recheck before the engine builds the next round's loadout, even if an item was picked up in the break.
                if (beforeRestart && member.Player is { } p && Alive(p) && p.PlayerPawn.Raw == member.PawnHandle)
                    StripArenaGear(p);
            }
            catch (Exception ex) { Logger.LogError(ex, "Cannot clear parked inventory {Slot}", member.Slot); }
            try { Freeze(member, false); }
            catch (Exception ex) { Logger.LogError(ex, "Cannot release parked player {Slot}", member.Slot); }
        }
        _parked.Clear();
        WatchParked();
    }

    private (bool T, bool CT) ObserveMapPlayers()
    {
        bool t = false, ct = false;
        foreach (var p in Players())
        {
            if (!IsDuelist(p) || Temporary(p)) continue;
            if (p.TeamNum == 2) t = true;
            if (p.TeamNum == 3) ct = true;
            if (t && ct) break;
        }
        _round.ObserveMap(t, ct);
        return (t, ct);
    }

    private static bool Enabled(string name) =>
        ConVar<bool>.Find(name)?.ValueAsString is "1" or "true" or "True";

    private void PollRestart()
    {
        bool isolated = _matches.Any(m => m.HoldsRestart);
        // After the very last spectator returns, CS2 can re-check elimination on later ticks.
        if (!_ended && !isolated && _round.ArenaOnlySide) ObserveMapPlayers();
        if (_restart == null && _releaseAt == null && !isolated) return;
        if (_restart != null && !isolated) ReleaseRestart();
        if (Proxy is not { } proxy || proxy.GameRules is not { } rules || rules.GameRestart) return;
        if (!_ended)
        {
            // Temporary pawns can keep a defeated team alive in the engine's player count.
            if (isolated && !_mainResolved && !rules.WarmupPeriod && !rules.FreezePeriod &&
                !rules.GamePaused && !rules.LoadingRoundBackupData && !rules.TeamIntroPeriod &&
                !rules.TargetBombed && !rules.BombDefused && !TimeExpired(rules) && rules.RoundWinStatus == 0)
            {
                var (t, ct) = ObserveMapPlayers();
                int team = Flow.MainWinner(_round.HadBothTeams, t, ct, _bomb || rules.BombPlanted);
                // Let CS2 handle normal elimination. Intervene only if an arena body
                // still counts for the eliminated team and is preventing the native win.
                if (team != 0 && _matches.Any(m => m.HoldsRestart && m.Sides.Any(x =>
                    x.Team != team && x.Temporary && x.Player is { } p && Alive(p))) &&
                    !Enabled("mp_ignore_round_win_conditions") &&
                    !Enabled(team == 2 ? "mp_respawn_on_death_ct" : "mp_respawn_on_death_t"))
                {
                    EndRoundWithCredit(team);
                    _mainResolved = _ended || rules.RoundWinStatus != 0;
                }
            }
            return;
        }

        // CS2 can already have copied the convar to an absolute deadline before round_end fires.
        if (rules.RestartRoundTime <= 0 || rules.WarmupPeriod) return;
        float? target = _releaseAt;
        if (_restart?.EndedAt != null)
        {
            var last = _matches.Where(m => m.HoldsRestart).Select(m => (double?)m.Flow.FightDeadline).Max();
            target = _restart.Deadline(Now, last);
        }
        if (target is not float deadline) return;
        if (Math.Abs(rules.RestartRoundTime - deadline) > .05f)
        {
            rules.RestartRoundTime = deadline;
            Utilities.SetStateChanged(proxy, "CCSGameRulesProxy", "m_pGameRules");
        }
        _releaseAt = null;
    }
}
