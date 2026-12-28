using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using Microsoft.Extensions.Logging;

namespace K4Duels;

public sealed partial class Plugin
{
    private BaseMemoryFunction? _winCheck;
    private bool _terminationHooked, _teamCheckOnly;
    private bool _loggedScoreGuard, _loggedBlockedEnd;
    private RoundCredit? _pendingCredit;

    private static (CCSTeam? T, CCSTeam? CT) PlayingTeams()
    {
        CCSTeam? t = null, ct = null;
        foreach (var team in Utilities.FindAllEntitiesByDesignerName<CCSTeam>("cs_team_manager"))
        {
            if (!team.IsValid) continue;
            if (team.TeamNum == 2) t = team;
            if (team.TeamNum == 3) ct = team;
        }
        return (t, ct);
    }

    private void EndRoundWithCredit(int? team)
    {
        if (_ended || Rules is not { WarmupPeriod: false, GameRestart: false, LoadingRoundBackupData: false, RoundWinStatus: 0 } rules) return;
        var reason = team switch
        {
            2 => RoundEndReason.TerroristsWin,
            3 => RoundEndReason.CTsWin,
            _ => RoundEndReason.RoundDraw
        };
        // TerminateRound may announce a winner without crediting the team.
        if (team is 2 or 3 && PlayingTeams() is ({ } t, { } ct))
            _pendingCredit = new RoundCredit(team.Value, (int)reason, rules.RoundStartCount, t.Score, ct.Score);
        try { rules.TerminateRound(RestartDelay, reason); }
        finally
        {
            // An unconfirmed, vetoed call must never be applied to a later natural win.
            if (!_ended && rules.RoundWinStatus == 0) _pendingCredit = null;
        }
    }

    private void ConfirmRoundCredit(EventRoundEnd e)
    {
        if (_pendingCredit is not { } credit) return;
        if (!credit.Confirm(e.Winner, e.Reason)) { _pendingCredit = null; return; }
        Server.NextFrame(() =>
        {
            if (_pendingCredit != credit) return; // restart, map change or unload
            _pendingCredit = null;
            if (!_ended || Rules is not { WarmupPeriod: false, GameRestart: false,
                LoadingRoundBackupData: false, SwitchingTeamsAtRoundReset: false } current) return;
            var (t, ct) = PlayingTeams();
            if (t == null || ct == null || !credit.TrySettle(current.RoundStartCount, t.Score, ct.Score)) return;
            var winner = credit.Winner == 2 ? t : ct;
            winner.Score++;
            Utilities.SetStateChanged(winner, "CTeam", "m_iScore");
            Logger.LogInformation("K4 Duels: добавлено пропущенное очко команды {Team}, T {T}, CT {CT}",
                credit.Winner, t.Score, ct.Score);
        });
    }

    // Linux has a separate team elimination test. Windows inlines it into CheckWinConditions.
    private const string TeamEliminationLinux = "55 89 D0 48 89 E5 41 57 41 56 41 55 41 54 53 48 89 FB 89 CF 48 83 EC ? 48 8B 15";
    private const string CheckWinConditionsLinux = "48 8B 05 ? ? ? ? 80 78 58 00 0F 85 ? ? ? ? 55 48 89 E5 41 54 53 48 89 FB 48 83 EC ? 80 BF";
    private const string CheckWinConditionsWindows = "48 89 5C 24 ? 55 56 57 41 56 41 57 48 8D 6C 24 ? 48 81 EC ? ? ? ? 48 8B 05 ? ? ? ? 48 8B F9 80 78 58 00 0F 85";
    private static BaseMemoryFunction Termination => OperatingSystem.IsWindows()
        ? VirtualFunctions.TerminateRoundFuncWindows : VirtualFunctions.TerminateRoundFuncLinux;

    private void HookRoundGuards()
    {
        if (Termination.Handle == 0) throw new InvalidOperationException("Missing CounterStrikeSharp gamedata for TerminateRound");
        Termination.Hook(PreventPrematureWin, HookMode.Pre);
        _terminationHooked = true;
        try
        {
            HookScoreGuard();
        }
        catch
        {
            UnhookRoundGuards();
            throw;
        }
    }

    private void UnhookRoundGuards()
    {
        if (_winCheck != null) Unhook(_winCheck, PreventArenaScore);
        _winCheck = null;
        if (_terminationHooked) Unhook(Termination, PreventPrematureWin);
        _terminationHooked = false;
    }

    // CSS does not forget the callback of a removed hook. It would keep the whole old plugin in memory after a reload.
    private static void Unhook(BaseMemoryFunction function, Func<DynamicHook, HookResult> handler)
    {
        function.Unhook(handler, HookMode.Pre);
        FunctionReference.Remove(FunctionReference.Create(handler).Identifier);
    }

    private void HookScoreGuard()
    {
        BaseMemoryFunction? check = OperatingSystem.IsLinux()
            ? new MemoryFunctionWithReturn<nint, int, int, int, int, bool, bool>(TeamEliminationLinux) : null;
        _teamCheckOnly = check != null && check.Handle != 0;
        if (!_teamCheckOnly)
            check = new MemoryFunctionWithReturn<nint, bool>(
                OperatingSystem.IsWindows() ? CheckWinConditionsWindows : CheckWinConditionsLinux);
        if (check == null || check.Handle == 0)
        {
            Logger.LogWarning("K4 Duels: ранняя проверка победы не найдена. TerminateRound не гарантирует сохранение счёта");
            return;
        }
        check.Hook(PreventArenaScore, HookMode.Pre);
        _winCheck = check;
        Logger.LogInformation("K4 Duels: защита счёта подключена ({Check})",
            _teamCheckOnly ? "TeamElimination" : "CheckWinConditions");
    }

    private static bool TimeExpired(CCSGameRules rules) =>
        !rules.FreezePeriod && !rules.BombPlanted && rules.RoundTime > 0 &&
        Now >= rules.RoundStartTime + rules.RoundTime;

    // CS2 credits the team BEFORE TerminateRound. Two ChangeTeam calls can otherwise award two points.
    private HookResult PreventArenaScore(DynamicHook hook)
    {
        if (_ended || !_round.HasArena) return HookResult.Continue;
        var rules = hook.GetParam<CCSGameRules>(0);
        if (rules.WarmupPeriod || rules.GameRestart || rules.LoadingRoundBackupData || rules.RoundWinStatus != 0)
            return HookResult.Continue;
        if (!_teamCheckOnly && (rules.TargetBombed || rules.BombDefused ||
            rules.HostagesRescued > 0 && rules.HostagesRemaining == 0)) return HookResult.Continue;
        if (!_round.BlockElimination(_silent.Count != 0, TimeExpired(rules)))
            return HookResult.Continue;
        hook.SetReturn(false);
        if (!_loggedScoreGuard)
        {
            _loggedScoreGuard = true;
            Logger.LogInformation("K4 Duels: проверка выбывания пропущена до начисления очков, обе стороны на карте {Both}",
                _round.HadBothTeams);
        }
        return HookResult.Handled;
    }

    private HookResult PreventPrematureWin(DynamicHook hook)
    {
        if (_ended || !_round.HasArena) return HookResult.Continue;
        var reason = (RoundEndReason)hook.GetParam<int>(OperatingSystem.IsWindows() ? 2 : 1);
        if (reason is not (RoundEndReason.CTsWin or RoundEndReason.TerroristsWin or RoundEndReason.RoundDraw))
            return HookResult.Continue;
        // Finish removes the match before ChangeTeam/CommitSuicide. Both can call
        // TerminateRound synchronously and CS2 may retry after the last pair has gone.
        var rules = Rules;
        if (rules is not { WarmupPeriod: false, GameRestart: false, LoadingRoundBackupData: false })
            return HookResult.Continue;
        if (!_round.BlockArenaEnd((int)reason, _silent.Count != 0, TimeExpired(rules)))
            return HookResult.Continue;
        if (!_loggedBlockedEnd)
        {
            _loggedBlockedEnd = true;
            Logger.LogInformation("K4 Duels: отменено завершение раунда из-за арены ({Reason})", reason);
        }
        return HookResult.Handled;
    }
}
