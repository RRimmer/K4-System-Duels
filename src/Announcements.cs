using CounterStrikeSharp.API;
using Microsoft.Extensions.Logging;
using System.Text;

namespace K4Duels;

public sealed partial class Plugin
{
    private static string ChatName(Member member)
    {
        // Leave room for both names, translated rules and the result in one chat line.
        int bytes = 0;
        var name = new StringBuilder();
        foreach (var rune in member.Name.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > 44) { name.Append('…'); break; }
            name.Append(rune);
        }
        return $"\x0B{name}\x01";
    }

    private void Broadcast(Match m, string key, Member a, Member b, string detail = "")
    {
        try
        {
            var weapon = L("weapon." + m.Terms.Weapon);
            var mode = L("mode." + (int)m.Terms.Mode);
            string body = L(key, ChatName(a), ChatName(b), weapon, mode, detail);
            Server.PrintToChatAll($" \x04{L("chat.prefix")}\x01 {body}");
        }
        catch (Exception ex) { Logger.LogWarning(ex, "Cannot broadcast duel {Key}", key); }
    }

    private void AnnounceStart(Match m) => Broadcast(m, "chat.started", m.A, m.B);
    private void AnnounceResult(Match m, Member? winner, bool scored, string reason)
    {
        if (!scored) Broadcast(m, "chat.aborted", m.A, m.B, reason);
        else if (winner == null) Broadcast(m, "chat.duelTied", m.A, m.B);
        else Broadcast(m, "chat.duelWon", winner, m.Other(winner));
    }
}
