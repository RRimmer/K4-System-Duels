using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using Microsoft.Extensions.Logging;

namespace K4Duels;

public sealed partial class Plugin
{
    private sealed class Draft(ulong owner, string map, Arena? original)
    {
        internal readonly ulong Owner = owner;
        internal readonly string Map = map;
        internal readonly Arena? Original = original;
        internal Arena Value = original ?? new();
        internal double NameUntil;
    }
    private readonly Dictionary<int, Draft> _drafts = [];

    private void RefreshArenas()
    {
        foreach (var m in _matches.Where(m => m.Flow.Stage == Stage.Configure).ToArray())
        {
            if (m.Choice != null && !Free.Any(a => a.Name == m.Choice))
            {
                m.Choice = null;
                m.ChooseAgain = true;
                m.Notice = L("arena.selectAgain");
            }
            m.LastSecond = -1;
        }
        foreach (var v in _views.Values.ToArray())
        {
            try { v.Refresh?.Invoke(); }
            catch (Exception ex) { Logger.LogError(ex, "Refresh arena list"); }
        }
    }

    private void AdminList(CCSPlayerController p, int page = 0, string message = "")
    {
        if (!Human(p) || !Creator(p) || MatchOf(p.Slot) != null) return;
        _drafts.Remove(p.Slot);
        var v = Window(p, L("menu.admin"), Access.Creator);
        v.Show("context", MapKey);
        v.On("admin");
        v.Text["free"] = L("arena.free", Free.Count(), Arenas.Length);
        v.Bind("new", () => Edit(p, new Draft(p.SteamID, MapKey, null)));
        page = Math.Clamp(page, 0, Math.Max(0, (Arenas.Length - 1) / 6));
        int i = 0;
        foreach (var a in Arenas.Skip(page * 6).Take(6))
        {
            var id = "admin" + i;
            v.On(id);
            v.Text[id + "-name"] = a.Name;
            v.Text[id + "-file"] = !a.Ready ? L("arena.needsPoints") : a.Picture is { } file ? file + ".png" : L("arena.noImage");
            Picture(v, p, "thumb" + i, a, () => AdminList(p, page));
            if (Occupied(a)) v.On(id, "locked");
            else v.Bind("edit" + i, () => Edit(p, new Draft(p.SteamID, MapKey, a)));
            i++;
        }
        v.Paging(page, (Arenas.Length + 5) / 6, n => AdminList(p, n));
        if (message.Length > 0) v.Show("note", message);
        else if (Arenas.Length == 0) v.Show("note", L("arena.empty"));
        v.Refresh = () => AdminList(p, page);
        v.Button("back", L("menu.back"), () => Home(p));
        Paint(p, v);
    }

    private bool Editable(CCSPlayerController p, Draft d) =>
        Human(p) && Creator(p) && p.SteamID == d.Owner && MapKey == d.Map && MatchOf(p.Slot) == null &&
        (d.Original == null || Arenas.Contains(d.Original) && !Occupied(d.Original));

    private void Edit(CCSPlayerController p, Draft draft, string message = "")
    {
        if (!Editable(p, draft)) { AdminList(p, 0, L("arena.invalid")); return; }
        _drafts[p.Slot] = draft;
        draft.NameUntil = 0;
        var a = draft.Value;
        bool creating = draft.Original == null;
        var v = Window(p, creating ? L("arena.create") : L("arena.editTitle"), Access.Creator);
        v.Show("context", MapKey);
        if (creating || a.Picture == null)
        {
            v.On("plan");
            if (a.CT != null) v.On("plan", "has-ct");
            if (a.T != null) v.On("plan", "has-t");
            if (!creating) v.Show("context", a.Name);
        }
        else Banner(v, p, a, () => Edit(p, draft));
        void Mark(bool t)
        {
            if (!Editable(p, draft)) { AdminList(p); return; }
            if (Position(p) is not { Valid: true } point)
            {
                Edit(p, draft, L("arena.stand")); return;
            }
            draft.Value = t ? a with { T = point } : a with { CT = point };
            if (draft.Value.Ready) { AskArenaName(p, draft); return; }
            Close(p);
            Tell(p, draft.Value.T != null && draft.Value.CT != null
                ? L("arena.close")
                : L("arena.marked", t ? L("player.t") : L("player.ct")));
        }
        void Visit(Point point)
        {
            if (!Editable(p, draft) || !Alive(p)) return;
            Close(p);
            Warp(p.PlayerPawn.Value!, point);
        }
        v.On("points");
        v.Bind("ct", () => Mark(false)); v.Bind("t", () => Mark(true));
        if (a.CT != null) { v.On("ct", "active"); v.Row(0, L("arena.goCT"), "", () => Visit(a.CT)); }
        if (a.T != null) { v.On("t", "active"); v.Row(1, L("arena.goT"), "", () => Visit(a.T)); }
        if (a.Ready) v.Row(2, creating ? L("arena.name") : L("arena.rename"), "", () => AskArenaName(p, draft));
        v.Show("note", message.Length > 0 ? message : L("arena.help"));
        v.Button("back", L("menu.back"), () => AdminList(p));
        if (draft.Original is { } original)
        {
            v.Button("erase", L("arena.delete"), () =>
            {
                var confirm = Window(p, L("arena.deleteTitle"), Access.Creator);
                Banner(confirm, p, a, () => Edit(p, draft));
                confirm.Show("note", L("arena.deleteHelp"));
                confirm.Button("back", L("menu.cancel"), () => Edit(p, draft));
                confirm.Button("erase", L("arena.delete"), () => AdminList(p, 0, SaveArena(original, null) ?? L("arena.deleted")));
                Paint(p, confirm);
            });
            if (a.Ready) v.Button("send", L("arena.save"), () => SaveDraft(p, draft, original.Name));
        }
        Paint(p, v);
    }

    private void AskArenaName(CCSPlayerController p, Draft d)
    {
        if (!Editable(p, d) || !d.Value.Ready) return;
        Close(p);
        d.NameUntil = Now + 45;
        Tell(p, L("arena.prompt"));
    }

    private HookResult ArenaChat(CCSPlayerController? p, CommandInfo info)
    {
        if (!Human(p) || !_drafts.TryGetValue(p!.Slot, out var d) || d.NameUntil <= Now || info.ArgCount < 2)
            return HookResult.Continue;
        string input = info.ArgString.Trim().Trim('"').Trim();
        if (input.StartsWith('!') || input.StartsWith('/')) return HookResult.Continue;
        if (!Editable(p, d))
        {
            _drafts.Remove(p.Slot); Tell(p, L("arena.changed"));
            return HookResult.Handled;
        }
        SaveDraft(p, d, input);
        return HookResult.Handled;
    }

    private void SaveDraft(CCSPlayerController p, Draft draft, string name)
    {
        if (!Editable(p, draft)) { AdminList(p); return; }
        var a = draft.Value with { Name = name, Image = Arena.ImageFor(name) ?? draft.Original?.Picture };
        string? error = SaveArena(draft.Original, a);
        if (error != null) { Tell(p, error); return; }
        _drafts.Remove(p.Slot);
        Tell(p, L("arena.saved", name));
        var owner = p.SteamID;
        AddTimer(.2f, () =>
        {
            if (Human(p) && p.SteamID == owner && MatchOf(p.Slot) == null)
                AdminList(p, Array.IndexOf(Arenas, a) / 6, L("arena.saved", name));
        });
    }
}
