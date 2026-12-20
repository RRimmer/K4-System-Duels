using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Extensions;

namespace K4Duels;

public sealed partial class Plugin
{
    // These controls are independent of menu navigation and never request input.
    private readonly KnifePrompt _prompt = new();
    private readonly Dictionary<int, int> _tips = [];
    private readonly Dictionary<string, string> _markers = [];
    private double _nextIndicators;

    private void ResetIndicators()
    {
        HideTips();
        _prompt.Reset();
        _nextIndicators = 0;
        ClearMarkers();
    }

    private void ClearMarkers()
    {
        if (_hud is { IsValid: true })
            foreach (var id in _markers.Keys) _hud.SetHasClass(id, "on", false);
        _markers.Clear();
    }

    private void HideTip(int slot)
    {
        if (!_tips.Remove(slot, out int step) || _hud is not { IsValid: true } ||
            Utilities.GetPlayerFromSlot(slot) is not { IsValid: true } p) return;
        _hud.SetHasClassForPlayer(p, "kd-tip", "on", false);
        _hud.SetHasClassForPlayer(p, "kd-tip-fill", "pct" + step, false);
    }

    private void HideTips()
    {
        _prompt.Hide();
        foreach (int slot in _tips.Keys.ToArray()) HideTip(slot);
    }

    private void Tip(CCSPlayerController p, int remaining)
    {
        var hud = Hud();
        int slot = p.Slot;
        int step = remaining == KnifePrompt.Duration * 10 ? 10 : (remaining - 1) / 5;
        if (_tips.TryGetValue(slot, out int prior))
        {
            if (prior == step) return;
            hud.SetHasClassForPlayer(p, "kd-tip-fill", "pct" + prior, false);
        }
        else
        {
            hud.SetDialogVariableStringForPlayer(p, "kd-tip-title", "v", L("duel.promptTitle"));
            hud.SetDialogVariableStringForPlayer(p, "kd-tip-body", "v", L("duel.promptText"));
            hud.SetHasClassForPlayer(p, "kd-tip", "on", true);
        }
        hud.SetDialogVariableStringForPlayer(p, "kd-tip-clock", "v", $"0:{(remaining + 9) / 10:00}");
        hud.SetHasClassForPlayer(p, "kd-tip-fill", "pct" + step, true);
        _tips[slot] = step;
    }

    private void PollIndicators()
    {
        if (Now < _nextIndicators) return;
        _nextIndicators = Now + (_tips.Count == 0 ? .25 : .08);
        bool showMarks = _matches.Any(m => m.Teleported && m.Flow.Committed);
        if (!showMarks && _markers.Count != 0) ClearMarkers();
        bool check = _queue != null && !_ended && !_bomb && Free.Any() && !_matches.Any(m => m.Flow.Live);
        if (!check && !showMarks) { if (_tips.Count != 0) HideTips(); return; }
        var players = Utilities.GetPlayers();
        if (showMarks) UpdateMarkers(players);
        if (!check) { HideTips(); return; }

        var alive = players.Where(p => IsDuelist(p) && !Temporary(p)).Take(3).ToArray();
        if (alive.Length != 2 || alive[0].TeamNum == alive[1].TeamNum || alive.Any(p => MatchOf(p.Slot) != null))
        {
            HideTips();
            return;
        }
        bool bot = alive.Any(p => p.IsBot);
        var eligible = alive.Where(p => Human(p) && (bot ? SoloCreator(p) : _cooldown.GetValueOrDefault(p.SteamID) <= Now)
            && (_profiles.GetValueOrDefault(p.SteamID)?.Tips ?? true)
            && _profiles.GetValueOrDefault(alive[0] == p ? alive[1].SteamID : alive[0].SteamID)?.AlwaysDecline != true).ToArray();
        if (eligible.Length == 0 || !RoundOK(true, bot)) { HideTips(); return; }
        int remaining = _prompt.Remaining(alive[0].EntityHandle.Raw, alive[1].EntityHandle.Raw, Now);
        if (remaining <= 0) { HideTips(); return; }
        foreach (int slot in _tips.Keys.ToArray()) if (!eligible.Any(p => p.Slot == slot)) HideTip(slot);
        foreach (var p in eligible) Tip(p, remaining);
    }

    private void UpdateMarkers(IEnumerable<CCSPlayerController> players)
    {
        var hud = Hud();
        var next = new Dictionary<string, string>();
        // The native avatar panels are client-owned. Reserve the full team row, including dead players.
        foreach (int team in new[] { 3, 2 })
        {
            string prefix = team == 3 ? "kd-ct-" : "kd-t-";
            var roster = players.Where(p => p.IsValid && !p.IsHLTV && p.TeamNum == team)
                .OrderBy(p => p.Slot).ToArray();
            var largeTeam = new List<string>();
            for (int i = 0; i < roster.Length; i++)
            {
                var player = roster[i];
                if (MatchOf(player.Slot) is not { Teleported: true, Flow.Committed: true } m ||
                    m.Find(player.Slot) is not { } member) continue;
                if (roster.Length > 10) largeTeam.Add(member.Name);
                else next[prefix + i] = member.Name;
            }
            if (largeTeam.Count != 0) next[prefix + "list"] = string.Join("  ·  ", largeTeam);
        }
        foreach (var id in _markers.Keys.Except(next.Keys).ToArray())
        {
            hud.SetHasClass(id, "on", false);
            _markers.Remove(id);
        }
        foreach (var (id, name) in next)
        {
            if (_markers.GetValueOrDefault(id) == name) continue;
            hud.SetDialogVariableString(id + "-name", "v", name);
            hud.SetDialogVariableString(id + "-label", "v", L("duel.marker"));
            hud.SetHasClass(id, "on", true);
            _markers[id] = name;
        }
    }
}
