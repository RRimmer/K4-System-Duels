using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Capabilities;
using K4SharedApi;
using Microsoft.Extensions.Logging;

namespace K4Duels;

public sealed partial class Plugin
{
    private static readonly PlayerCapability<IPlayerAPI> K4 = new("k4-system:sharedapi-player");
    private double _nextRewards, _nextK4Warning;
    // Everybody whose PendingXp is not 0. Most of the time nobody waits, and then there is nothing to search.
    private readonly HashSet<ulong> _payouts = [];

    private IPlayerAPI? K4Account(CCSPlayerController player)
    {
        try
        {
            var api = K4.Get(player);
            if (api is { IsLoaded: true, IsValid: true, IsPlayer: true } && api.Controller.SteamID == player.SteamID) return api;
        }
        catch (KeyNotFoundException)
        {
            // K4-System is not installed or has not registered its API yet. Do not raise this exception twice a second for every pending payout.
            _nextRewards = Math.Max(_nextRewards, Now + 2);
        }
        catch (Exception e) { WarnK4(e.Message); }
        return null;
    }

    private void WarnK4(string message)
    {
        if (Now < _nextK4Warning) return;
        _nextK4Warning = Now + 30;
        Logger.LogWarning("K4 Shared API: {Error}", message);
    }

    private int? K4Points(CCSPlayerController player)
    {
        var api = K4Account(player);
        if (api == null) return null;
        try { return api.Points; }
        catch (Exception e) { WarnK4(e.Message); return null; }
    }

    // The largest stake both players can cover right now. Null means K4 cannot report one of the balances yet.
    private int? StakeLimit(Match m)
    {
        if (m.Flow.Practice || m.A.Bot || m.B.Bot) return 0;
        if (m.A.Player is not { } a || m.B.Player is not { } b) return null;
        return K4Points(a) is int pa && K4Points(b) is int pb ? Math.Min(pa, pb) : null;
    }

    private static int AddTarget(int points, int amount) => (int)Math.Min((long)points + amount, int.MaxValue);

    // Called on the game thread. K4 can reject an invalid player or a profile that is not loaded yet.
    private bool TryCredit(CCSPlayerController player, int amount)
    {
        if (amount <= 0) return true;
        var api = K4Account(player);
        if (api == null) return false;
        try
        {
            int before = api.Points;
            int target = AddTarget(before, amount);
            if (target == before) return true;
            try { api.Points = target; }
            catch (Exception e) { WarnK4(e.Message); }
            if (api.Points == target) return true;
            if (api.Points != before) api.Points = before;
        }
        catch (Exception e) { WarnK4(e.Message); }
        return false;
    }

    // Takes the stake from one player. Partial or failed holds are returned by SettleStake when the match ends.
    private string? TakeStake(Member side, int amount)
    {
        if (side.Bot || side.Player is not { } player) return L("chat.stakeUnavailable");
        var profile = Data(side.Id, side.Name);
        if (profile.HeldXp != 0) return L("chat.stakeUnavailable");
        var api = K4Account(player);
        if (api == null) return L("chat.stakeUnavailable");
        try
        {
            int before = api.Points;
            if (before < amount) return L("chat.stakeLow");
            int target = before - amount;
            try { api.Points = target; }
            catch (Exception e) { WarnK4(e.Message); }
            if (api.Points == target)
            {
                profile.HeldXp = amount;
                SavePlayers(side.Id);
                return null;
            }
            if (api.Points != before) api.Points = before;
        }
        catch (Exception e) { WarnK4(e.Message); }
        return L("chat.stakeUnavailable");
    }

    private string? ReserveStake(Match m)
    {
        int amount = m.Flow.Xp;
        if (amount <= 0 || m.Flow.Practice) return null;
        if (m.A.Bot || m.B.Bot) return L("chat.stakeUnavailable");
        if (TakeStake(m.A, amount) is { } first) return first;
        if (TakeStake(m.B, amount) is { } second) return second;
        m.StakeReserved = true;
        return null;
    }

    private bool Credit(Member side, int amount)
    {
        if (amount <= 0) return true;
        if (side.Player is { } player && TryCredit(player, amount)) return true;
        Data(side.Id, side.Name).AddPendingXp(amount);
        _payouts.Add(side.Id);
        SavePlayers(side.Id);
        return false;
    }

    // Both stakes were taken up front. A win pays the whole pot to the winner, otherwise each player gets their stake back.
    private void SettleStake(Match m, Member? winner, bool scored)
    {
        if (m.Flow.Practice || m.A.Bot || m.B.Bot) return;
        var pa = Data(m.A.Id, m.A.Name);
        var pb = Data(m.B.Id, m.B.Name);
        int heldA = pa.HeldXp, heldB = pb.HeldXp;
        if (heldA == 0 && heldB == 0) return;
        pa.HeldXp = 0;
        pb.HeldXp = 0;
        bool won = scored && m.StakeReserved && winner is not null && (winner == m.A || winner == m.B);
        if (won)
        {
            int pot = (int)Math.Min((long)heldA + heldB, int.MaxValue);
            Member w = winner!;
            Member l = m.Other(w);
            bool paid = Credit(w, pot);
            SavePlayers(m.A.Id, m.B.Id);
            if (w.Player is { } wp) Tell(wp, L("chat.stakeWon", m.Flow.Xp));
            if (l.Player is { } lp) Tell(lp, L("chat.stakeLost", m.Flow.Xp));
            if (!paid && w.Player is { } waiting) Tell(waiting, L("chat.xpPending", pot));
            return;
        }
        bool paidA = heldA == 0 || Credit(m.A, heldA);
        bool paidB = heldB == 0 || Credit(m.B, heldB);
        SavePlayers(m.A.Id, m.B.Id);
        if (heldA > 0 && m.A.Player is { } ap)
        {
            Tell(ap, L("chat.stakeReturned", heldA));
            if (!paidA) Tell(ap, L("chat.xpPending", heldA));
        }
        if (heldB > 0 && m.B.Player is { } bp)
        {
            Tell(bp, L("chat.stakeReturned", heldB));
            if (!paidB) Tell(bp, L("chat.xpPending", heldB));
        }
    }

    private void PollRewards()
    {
        if (Now < _nextRewards) return;
        _nextRewards = Now + .5;
        if (_queue == null || _payouts.Count == 0) return;
        foreach (var player in Players())
        {
            if (!_payouts.Contains(player.SteamID) || !Human(player)) continue;
            var profile = _profiles[player.SteamID];
            int amount = profile.PendingXp;
            if (!TryCredit(player, amount)) continue;
            profile.PendingXp = 0;
            _payouts.Remove(player.SteamID);
            SavePlayers(player.SteamID);
            Tell(player, L("chat.xpPaid", amount));
        }
    }

    // A crash can leave held stakes without a match. Treat them as refunds that wait for the next payout check.
    private void RecoverHeldStakes()
    {
        if (_queue == null) return;
        int count = 0;
        foreach (var (id, profile) in _profiles)
        {
            if (profile.PendingXp > 0) _payouts.Add(id);
            if (profile.HeldXp <= 0) continue;
            profile.AddPendingXp(profile.HeldXp);
            _payouts.Add(id);
            profile.HeldXp = 0;
            _queue.Player(id, profile);
            count++;
        }
        if (count == 0) return;
        _queue.Poll(Warn);
        Logger.LogWarning("K4 Duels SQL: возвращено удержанных ставок после перезапуска: {Count}.", count);
    }
}
