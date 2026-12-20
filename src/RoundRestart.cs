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
        if (_restart == null)
        {
            _restart = new RestartWindow(RestartDelay);
            RestartDelay = _restart.Extended;
        }
        m.Teleported = true;
    }

    private void ReleaseRestart()
    {
        if (_restart == null || _matches.Any(other => other.Teleported)) return;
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
    }

    private (bool T, bool CT) ObserveMapPlayers()
    {
        bool t = false, ct = false;
        foreach (var p in Utilities.GetPlayers())
        {
            if (!IsDuelist(p) || Temporary(p)) continue;
            if (p.TeamNum == 2) t = true;
            if (p.TeamNum == 3) ct = true;
        }
        _round.ObserveMap(t, ct);
        return (t, ct);
    }

    private void PollRestart()
    {
        bool isolated = _matches.Any(m => m.Teleported && !m.Flow.Live);
        // After the very last spectator returns, CS2 can re-check elimination on later ticks.
        if (!_ended && !isolated && _round.ArenaOnlySide) ObserveMapPlayers();
        if (_restart == null && _releaseAt == null && !isolated) return;
        if (_restart != null && !_matches.Any(m => m.Teleported)) ReleaseRestart();
        if (Proxy is not { } proxy || proxy.GameRules is not { } rules || rules.GameRestart) return;
        if (!_ended)
        {
            // Temporary pawns can keep a defeated team alive in the engine's player count.
            if (!_mainResolved && !rules.WarmupPeriod && !rules.FreezePeriod && rules.RoundWinStatus == 0 && isolated)
            {
                var (t, ct) = ObserveMapPlayers();
                int team = Flow.MainWinner(_round.HadBothTeams, t, ct, _bomb || rules.BombPlanted);
                if (team != 0 && ConVar<bool>.Find("mp_ignore_round_win_conditions")?.Value != true)
                {
                    _mainResolved = true;
                    rules.TerminateRound(RestartDelay, team == 2 ? RoundEndReason.TerroristsWin : RoundEndReason.CTsWin);
                }
            }
            return;
        }

        // CS2 can already have copied the convar to an absolute deadline before round_end fires.
        if (rules.RestartRoundTime <= 0 || rules.WarmupPeriod) return;
        float? target = _releaseAt;
        if (_restart?.EndedAt != null)
        {
            var last = _matches.Where(m => m.Teleported).Select(m => (double?)m.Flow.FightDeadline).Max();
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
