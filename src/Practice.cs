using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;

namespace K4Duels;

public sealed partial class Plugin
{
    private sealed record BotRequest(Member Owner, double Deadline, double CheckAfter);
    private BotRequest? _practiceRequest;

    internal static bool BotPlayer(CCSPlayerController? player) =>
        player is { IsValid: true, IsBot: true, IsHLTV: false, Connected: PlayerConnectedState.Connected };

    private bool SoloCreator(CCSPlayerController player) =>
        Human(player) && Flow.CanPractice(Creator(player),
            Utilities.GetPlayers().Any(c => !c.IsBot && !c.IsHLTV && c.Slot != player.Slot));

    private void Practice(CCSPlayerController? player, CommandInfo _)
    {
        if (player != null && !ReadyForPlay(player)) return;
        if (player == null || !SoloCreator(player))
        {
            Tell(player, L("bot.solo"));
            return;
        }
        if (!Free.Any()) { Tell(player, L("bot.points")); return; }
        if (_matches.Count > 0 || _practiceRequest != null) { Tell(player, L("bot.pending")); return; }
        if (!Alive(player) || player.TeamNum is not (2 or 3)) { Tell(player, L("bot.join")); return; }
        if (_bomb || Rules?.BombPlanted == true) { Tell(player, L("bot.planted")); return; }

        int enemyTeam = player.TeamNum == 2 ? 3 : 2;
        var bots = Utilities.GetPlayers().Where(BotPlayer).ToArray();
        if (bots.Count(IsDuelist) > 1 || bots.Any(b => IsDuelist(b) && b.TeamNum != enemyTeam))
        {
            Tell(player, L("bot.one"));
            return;
        }

        // Wait for the next playable frame, including a possible round restart after bot_add.
        _practiceRequest = new BotRequest(new Member(player, player.TeamNum), Now + 30, Now + .25);
        if (!bots.Any(b => b.TeamNum == enemyTeam))
        {
            Server.ExecuteCommand(enemyTeam == 2 ? "bot_add_t" : "bot_add_ct");
            Tell(player, L("bot.request"));
        }
        else Tell(player, L("bot.waiting"));
    }

    private void PollPractice()
    {
        if (_practiceRequest is not { } request || Now < request.CheckAfter) return;
        _practiceRequest = null;
        if (_matches.Count > 0 || request.Owner.Player is not { } player) return;
        if (!SoloCreator(player) || !Free.Any() || player.TeamNum != request.Owner.Team || _bomb || Rules?.BombPlanted == true)
        {
            Tell(player, L("bot.changed"));
            return;
        }
        if (Now >= request.Deadline)
        {
            Tell(player, L("bot.timeout"));
            return;
        }
        if (RoundOK(true, true) && Alive(player) && LastEnemy(player) is { IsBot: true } opponent)
            Invite(player, opponent, true);
        else
            _practiceRequest = request with { CheckAfter = Now + .25 };
    }
}
