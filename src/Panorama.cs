using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Extensions;
using Microsoft.Extensions.Logging;

namespace K4Duels;

internal enum Access { Player, Creator, Session, Overlay, Result }

internal sealed class Screen(CCSPlayerController p, Access access, string title)
{
    internal readonly Access Access = access;
    internal readonly ulong Owner = p.SteamID;
    internal readonly Dictionary<string, string> Text = new() { ["title"] = title };
    internal readonly HashSet<(string Id, string Class)> Styles = access == Access.Overlay ? [("hud", "on")] : [("box", "on")];
    internal readonly Dictionary<string, Action> Actions = [];
    internal double Expires = Server.CurrentTime + 45;
    internal Action? Refresh;
    internal bool Inspecting;
    internal readonly bool Capture = access is not (Access.Overlay or Access.Result);

    internal void On(string id, string cls = "on") => Styles.Add((id, cls));
    internal void Show(string id, string value) { On(id); Text[id] = value; }
    internal void Bind(string id, Action? click)
    {
        if (click == null) On(id, "off"); else Actions[id] = click;
    }
    internal void Button(string id, string value, Action? click)
    {
        On(id); Text[id + "-text"] = value; Bind(id, click);
    }
    internal void Row(int index, string name, string detail, Action? click = null, bool selected = false, bool dim = false)
    {
        var id = $"line{index}";
        On(id); Text[id + "-name"] = name; Text[id + "-detail"] = detail;
        if (click != null) { Actions[id] = click; On(id, "link"); }
        if (selected) On(id, "chosen");
        if (dim) On(id, "off");
    }
    internal void Paging(int page, int max, Action<int> jump)
    {
        if (max <= 1) return;
        On("pages");
        Text["page"] = $"{page + 1} / {max}";
        Bind("prev", page > 0 ? () => jump(page - 1) : null);
        Bind("next", page + 1 < max ? () => jump(page + 1) : null);
    }
}

public sealed partial class Plugin
{
    private const string Layout = "panorama/layout/custom_game/k4_duels.vxml_c";
    private CCSCustomHudLayout? _hud;
    private readonly Dictionary<int, Screen> _views = [];
    private readonly Dictionary<int, double> _clicks = [];
    private readonly Dictionary<int, HashSet<(string Id, string Class)>> _seen = [];

    private CCSCustomHudLayout Hud()
    {
        if (_hud is { IsValid: true }) return _hud;
        var hud = Utilities.CreateEntityByName<CCSCustomHudLayout>("custom_hud_layout") ?? throw new InvalidOperationException(Layout);
        hud.StrLayout = Layout;
        hud.DispatchSpawn();
        _markers.Clear();
        _tips.Clear();
        _seen.Clear();
        _views.Clear();
        return _hud = hud;
    }
    private void Paint(CCSPlayerController p, Screen v)
    {
        var hud = Hud();
        string? last = null;
        bool shown = false;
        foreach (var (group, id, key) in Language.Labels)
        {
            // The labels of a group stand together, so look up each group only once.
            if (group != last) shown = v.Styles.Contains((last = group, "on"));
            if (shown) v.Text[id] = L(key);
        }
        int slot = p.Slot;
        var old = _views.GetValueOrDefault(slot);
        if (_seen.TryGetValue(slot, out var cache))
            foreach (var item in cache)
                if (!v.Styles.Contains(item)) hud.SetHasClassForPlayer(p, "kd-" + item.Id, item.Class, false);
        foreach (var (id, value) in v.Text)
            if (old == null || old.Text.GetValueOrDefault(id) != value) hud.SetDialogVariableStringForPlayer(p, "kd-" + id, "v", value);
        foreach (var item in v.Styles)
            if (cache == null || !cache.Contains(item)) hud.SetHasClassForPlayer(p, "kd-" + item.Id, item.Class, true);
        _seen[slot] = v.Styles;
        _views[slot] = v;
        if (!v.Capture)
        {
            if (old?.Capture == true) hud.SetInputCaptureEnabled(p, false);
        }
        else if (old?.Capture != true || !hud.IsInputCaptureEnabled(p))
        {
            // A chat command, the layout and the cursor must be delivered on separate frames.
            Delay(.2f, () =>
            {
                if (_hud == hud && hud.IsValid && Human(p) && p.SteamID == v.Owner &&
                    _views.TryGetValue(slot, out var current) && current.Capture && current.Owner == v.Owner)
                    hud.SetInputCaptureEnabled(p, true);
            });
        }
    }
    private void Scrub(int slot)
    {
        if (_hud is { IsValid: true } && Utilities.GetPlayerFromSlot(slot) is { IsValid: true } player)
        {
            _hud.SetHasClassForPlayer(player, "kd-tip", "on", false);
            for (int step = 0; step <= 10; step++) _hud.SetHasClassForPlayer(player, "kd-tip-fill", "pct" + step, false);
        }
        _tips.Remove(slot);
        _drafts.Remove(slot); _clicks.Remove(slot); _hits.Remove(slot); _views.Remove(slot);
        if (_hud is not { IsValid: true } || !_seen.TryGetValue(slot, out var cache)) return;
        if (Utilities.GetPlayerFromSlot(slot) is not { IsValid: true } p) return;
        _hud.SetInputCaptureEnabled(p, false);
        foreach (var (id, cls) in cache) _hud.SetHasClassForPlayer(p, "kd-" + id, cls, false);
        _seen.Remove(slot);
    }
    private void Close(CCSPlayerController p, bool keepResult = false)
    {
        if (keepResult && p.IsValid && _views.GetValueOrDefault(p.Slot) is { Access: Access.Result } card &&
            card.Owner == p.SteamID && card.Expires > Now) return;
        if (!p.IsValid || !_views.Remove(p.Slot, out var old) || _hud is not { IsValid: true }) return;
        if (old.Capture) _hud.SetInputCaptureEnabled(p, false);
        foreach (var root in new[] { "box", "hud", "count" })
        {
            _hud.SetHasClassForPlayer(p, "kd-" + root, "on", false);
            old.Styles.Remove((root, "on"));
        }
    }
    private void RefreshViews()
    {
        if (_views.Count == 0) return;
        if (_hud is not { IsValid: true })
        {
            _views.Clear(); _seen.Clear();
            foreach (var m in _matches.ToArray()) DrawMatch(m);
            return;
        }
        foreach (var (slot, v) in _views.ToArray())
        {
            if (v.Expires > Now) continue;
            if (Utilities.GetPlayerFromSlot(slot) is { IsValid: true } p) Close(p);
            else _views.Remove(slot);
        }
    }
    private void Clicked(CCSPlayerController p, CCSCustomHudLayout layout, string button)
    {
        if (!Human(p) || !layout.IsValid || _hud is not { IsValid: true } || _hud.Handle != layout.Handle ||
            !_views.TryGetValue(p.Slot, out var view) || p.SteamID != view.Owner || !button.StartsWith("kd-", StringComparison.Ordinal) ||
            !view.Actions.TryGetValue(button[3..], out var action) || _clicks.GetValueOrDefault(p.Slot) > Now) return;
        _clicks[p.Slot] = Now + .07;
        var match = MatchOf(p.Slot);
        if (view.Expires <= Now || view.Access == Access.Creator && (!Creator(p) || match != null) ||
            view.Access == Access.Session && (match == null || Now >= match.Flow.Until))
        {
            Close(p); return;
        }
        try { action(); }
        catch (Exception e)
        {
            Logger.LogError(e, "Panorama action {Button} failed", button);
            if (match != null) Finish(match, null, L("error.duel"));
            else Close(p);
        }
    }

    private Screen Window(CCSPlayerController p, string title, Access access = Access.Player)
    {
        var v = new Screen(p, access, title);
        if (title != L("menu.title") && title != L("menu.settings") && access != Access.Creator)
        {
            v.On("tools");
            v.Bind("tools", () => Prefs(p));
        }
        v.Actions["close"] = () =>
        {
            Close(p);
            if (MatchOf(p.Slot) is { } m) DrawMatch(m);
        };
        return v;
    }
    private void Home(CCSPlayerController p, string reason = "")
    {
        var v = Window(p, L("menu.title"));
        var profile = Data(p);
        var match = MatchOf(p.Slot);
        v.On("profile");
        v.Text["name"] = profile.Name;
        v.Text["team"] = p.TeamNum is 2 or 3 ? (Alive(p) ? L("player.alive") : L("player.dead")) + (p.TeamNum == 2 ? "  ·  " + L("player.t") : "  ·  " + L("player.ct")) : L("player.spectator");
        v.Text["balance"] = (profile.Wins + profile.Losses).ToString();
        v.Text["wins"] = profile.Wins.ToString();
        v.Text["losses"] = profile.Losses.ToString();
        int n = profile.Wins + profile.Losses;
        v.Text["ratio"] = n == 0 ? "—" : $"{profile.Wins * 100d / n:F1}%".Replace('.', ',');
        if (Restriction(p) != null) v.On("challenge", "locked");
        v.Button("challenge", L("menu.challenge"), () => Roster(p));
        if (reason != "") v.Show("reason", reason);
        if (match != null) v.Button("resume", L("menu.resume"), () => { Close(p); DrawMatch(match); });
        v.On("home");
        v.Bind("top", () => Leaderboard(p, 0));
        v.Bind("history", () => History(p, 0));
        v.Bind("settings", () => Prefs(p));
        if (Creator(p))
        {
            v.On("manage");
            v.Bind("manage", () =>
            {
                if (MatchOf(p.Slot) != null) Home(p, L("error.finish"));
                else if (_drafts.TryGetValue(p.Slot, out var draft)) Edit(p, draft);
                else AdminList(p);
            });
        }
        v.Refresh = () => Home(p);
        Paint(p, v);
    }

    private void Prefs(CCSPlayerController p)
    {
        var v = Window(p, L("menu.settings"));
        var d = Data(p);
        v.On("prefs");
        void Toggle(string id, bool state, Action change)
        {
            if (state) v.On(id, "active");
            v.Bind(id, () => { change(); SavePlayers(p.SteamID); Prefs(p); });
        }
        Toggle("auto", d.AlwaysAccept, () => d.AlwaysAccept = !d.AlwaysAccept);
        Toggle("decline", d.AlwaysDecline, () =>
        {
            d.AlwaysDecline = !d.AlwaysDecline;
            if (d.AlwaysDecline && MatchOf(p.Slot) is { } m && !m.Flow.Committed && m.B.Slot == p.Slot)
                Finish(m, null, L("chat.declined", m.B.Name));
        });
        Toggle("remember", d.Remember, () => d.Remember = !d.Remember);
        Toggle("tips", d.Tips, () => d.Tips = !d.Tips);
        v.Button("back", L("menu.back"), () =>
        {
            if (MatchOf(p.Slot) is { } m) { Close(p); DrawMatch(m); }
            else Home(p);
        });
        Paint(p, v);
    }

    private void Picture(Screen v, CCSPlayerController p, string id, Arena a, Action back)
    {
        if (a.Picture is not { } file) { v.On(id, "blank"); return; }
        v.On(id, "pic-" + file);
        v.Bind(id, () =>
        {
            var zoom = Window(p, a.Name, v.Access);
            zoom.On("box", "wide");
            zoom.Show("context", file + ".png");
            zoom.On("large");
            zoom.On("legend");
            zoom.On("large", "pic-" + file);
            zoom.Bind("large", back);
            zoom.Actions["close"] = back;
            zoom.Button("back", L("menu.back"), back);
            zoom.Inspecting = true;
            if (v.Access == Access.Session && MatchOf(p.Slot) is { } m) zoom.Expires = m.Flow.Until;
            Paint(p, zoom);
        });
    }

    private void Banner(Screen v, CCSPlayerController p, Arena a, Action back)
    {
        v.On("banner");
        v.Text["arena-name"] = a.Name;
        Picture(v, p, "cover", a, back);
    }

    private void Leaderboard(CCSPlayerController p, int page)
    {
        var v = Window(p, L("menu.top"));
        var ranked = _profiles.Values.Where(d => d.Wins + d.Losses > 0).ToArray();
        if (ranked.Length == 0) v.Show("note", L("menu.empty"));
        page = Math.Clamp(page, 0, Math.Max(0, (ranked.Length - 1) / 5));
        int i = 0;
        // Skip and Take right behind the sorting: .NET then sorts only the part that this page needs.
        foreach (var d in ranked.OrderByDescending(d => d.Wins).ThenBy(d => d.Losses).Skip(page * 5).Take(5))
            v.Row(i++, $"{page * 5 + i}.  {d.Name}", L("menu.winCount", d.Wins));
        v.Paging(page, (ranked.Length + 4) / 5, newPage => Leaderboard(p, newPage));
        v.Button("back", L("menu.back"), () => Home(p));
        Paint(p, v);
    }

    private void History(CCSPlayerController p, int requested)
    {
        var (page, pages, rows) = _history.Read(p.SteamID, requested, HistoryCutoff);
        var v = Window(p, L("menu.history"));
        v.On("box", "wide");
        if (rows.Length == 0) v.Show("note", L("menu.empty"));
        else v.On("records");
        int i = 0;
        foreach (var row in rows)
        {
            var id = "record" + i++;
            v.On(id);
            v.Text[id + "-names"] = row.Pair;
            v.Text[id + "-date"] = row.Date;
            v.Bind(id, () => HistoryDetails(p, page, row));
        }
        v.Paging(page, pages, n => History(p, n));
        v.Button("back", L("menu.back"), () => Home(p));
        Paint(p, v);
    }

    private void HistoryDetails(CCSPlayerController p, int page, DuelRecord row)
    {
        if (row.RecordedAt < HistoryCutoff) { History(p, page); return; }
        var v = Window(p, L("history.title"));
        v.On("box", "wide");
        v.On("box", "details");
        v.On("box", "summary");
        v.Show("sub", row.Pair);
        v.Row(0, L("history.date"), row.Date);
        bool old = row.Legacy != null;
        var kind = old ? "—" : L(row.Live ? "history.live" : "history.dead");
        if (row.Practice) kind += "  ·  " + L("player.practice");
        v.Row(1, L("history.type"), kind);
        v.Row(2, L("arena.map"), old ? "—" : row.Map);
        v.Row(3, L("history.arena"), old ? "—" : row.Arena);
        v.Row(4, L("history.result"), row.Outcome switch
        {
            1 => L("history.winner", row.Name1), -1 => L("history.winner", row.Name2),
            0 => L("duel.draw"), _ => L("history.unscored")
        });
        v.Row(5, L("setup.weapon"), row.Terms.Weapon < 0 ? "—" : L("weapon." + row.Terms.Weapon));
        v.Row(6, L("setup.kit"), old ? "—" : L("kit." + (int)row.Terms.Gear));
        v.Row(7, L("setup.mode"), old ? "—" : L("mode." + (int)row.Terms.Mode));
        v.Row(8, L("setup.duration"), old ? "—" : L("history.seconds", row.DurationMs / 1000d));
        int delta = row.Delta(p.SteamID);
        v.Row(9, L("setup.xp"), old ? "—" : row.Stake == 0 ? L("setup.noXp") :
            L("history.xp", row.Stake, delta.ToString("+0;-0;0")));
        v.Button("back", L("menu.back"), () => History(p, page));
        Paint(p, v);
    }
    private void Roster(CCSPlayerController p, int page = 0, uint? chosen = null)
    {
        if (Restriction(p) is { } why) { Home(p, why); return; }
        var v = Window(p, L("menu.opponent"));
        bool practice = SoloCreator(p);
        var candidates = Utilities.GetPlayers().Where(x => p.Slot != x.Slot &&
            (Human(x) || practice && BotPlayer(x) && x.TeamNum != 1) &&
            Flow.CanInvite(p.TeamNum, x.TeamNum, false, false, false))
            .OrderBy(x => Alive(x) || MatchOf(x.Slot) != null).ThenBy(x => x.PlayerName).ToArray();
        if (!candidates.Any(x => !Alive(x) && MatchOf(x.Slot) == null))
        {
            Home(p, L("menu.noOpponent"));
            return;
        }
        page = Math.Clamp(page, 0, Math.Max(0, (candidates.Length - 1) / 5));
        var entries = candidates.Skip(5 * page).Take(5).ToArray();
        // Bots can share SteamID 0. Bind a choice to one controller, including its serial.
        var pick = entries.FirstOrDefault(b => !Alive(b) && MatchOf(b.Slot) == null && (chosen == null || chosen == b.EntityHandle.Raw));
        uint? id = pick?.EntityHandle.Raw;
        v.Show("sub", p.TeamNum switch { 2 => L("player.ctName"), 3 => L("player.tName"), _ => L("player.allTeams") });
        int i = 0;
        foreach (var b in entries)
        {
            uint target = b.EntityHandle.Raw;
            bool busy = MatchOf(b.Slot) != null;
            var side = "line" + i + "-side";
            v.Show(side, b.TeamNum switch { 1 => L("player.specShort"), 2 => L("player.t"), _ => L("player.ct") });
            if (b.TeamNum == 2) v.On(side, "gold");
            string status = busy ? L("player.busy") : b.TeamNum == 1 ? L("player.spectator") :
                Alive(b) ? L("player.living") : b.IsBot ? L("player.practice") : L("player.ready");
            v.Row(i++, (b.IsBot ? L("player.bot") + " " : "") + Safe(b.PlayerName), status + (id == target ? "   ✓" : ""),
                busy || Alive(b) ? null : () => Roster(p, page, target), id == target, busy || Alive(b));
        }
        v.Paging(page, (candidates.Length + 4) / 5, n => Roster(p, n));
        v.Show("note", pick == null ? L("menu.noPage") :
            pick.IsBot ? L("bot.unranked") : L("menu.pick"));
        v.Button("back", L("menu.back"), () => Home(p));
        v.Button("send", pick == null ? L("menu.invite") : L("menu.inviteName", Safe(pick.PlayerName)), pick == null ? null : () =>
        {
            if (pick.IsValid && pick.EntityHandle.Raw == id && !Alive(pick) && (Human(pick) || BotPlayer(pick) && SoloCreator(p)))
                Invite(p, pick, false);
            else Roster(p, page);
        });
        Paint(p, v);
    }

    private void DrawMatch(Match m, bool force = false)
    {
        if (!_matches.Contains(m)) return;
        bool changed = m.Shown != m.Flow.Stage;
        m.Shown = m.Flow.Stage;
        var phase = m.Flow.Stage;
        var xpNotice = phase is Stage.Configure or Stage.Review ? ApplyXpMinimum(m) : null;
        int left = m.LastSecond = m.Flow.SecondsLeft(Now);
        foreach (var x in m.Sides)
        {
            if (x.Bot || x.Player is not { } p) continue;
            var old = _views.GetValueOrDefault(p.Slot);
            if (!changed && (old?.Access == Access.Player || !force && old?.Inspecting == true)) continue;
            if (m.Flow.Committed)
            {
                var context = $"{m.Arena.Name}   /   {L("weapon." + m.Terms.Weapon)}   /   {L("mode." + (int)m.Terms.Mode)}";
                if (phase == Stage.Countdown)
                    Countdown(p, Math.Clamp(left, 1, Flow.Start), context, m.Flow.Until);
                else if (changed)
                    Countdown(p, 0, context, Now);
                else if (!m.Flow.UsesRoundClock) Overlay(p, $"{m.A.Name}    •    0:{left:00}    •    {m.B.Name}", context, m.Flow.Until + 1);
                continue;
            }
            bool mine = x == m.A;
            bool preview = m.Flow.Practice && phase == Stage.Review;
            bool waiting = !preview && (phase == Stage.Configure) != mine;
            if (waiting && m.Flow.Live && m.Flow.Frozen && _settings.FreeLookBeforeStart)
            {
                Overlay(p, L(phase == Stage.Configure ? "duel.configuring" : "duel.reviewing", m.Other(x).Name),
                    $"0:{left:00}    ·    {L("duel.cancelHelp")}", m.Flow.Until);
                continue;
            }
            var v = Window(p, waiting ? L("duel.waiting") : phase switch
            {
                Stage.Invite => L("duel.invitation"),
                Stage.Configure => L("duel.configure"),
                _ => L("duel.review")
            }, Access.Session);
            void Cancel() => Finish(m, null, mine ? L("chat.cancelHost") : L("chat.cancelGuest"));
            v.Actions["close"] = Cancel;
            v.Button("cancel", mine ? L("menu.cancel") : L("duel.rejectButton"), Cancel);
            v.On("time");
            v.Text["clock"] = $"0:{left:00}";
            v.On("track");
            v.On("fill", "pct" + Math.Clamp((int)Math.Ceiling(10d * left / m.Flow.BarSeconds), 1, 10));
            if (left <= 3) v.On("clock", "red");
            if (waiting)
            {
                v.Show("sub", L(phase == Stage.Configure ? "duel.configuring" : phase == Stage.Invite ? "duel.answering" : "duel.reviewing", m.Other(x).Name));
                Vs(v, m);
                v.Show("note", m.Flow.Practice ? L("duel.botAccept") :
                    phase == Stage.Configure ? L("duel.next") : L("duel.waitReply"));
            }
            else if (phase == Stage.Invite)
            {
                Vs(v, m);
                v.Show("sub", L("duel.invites", m.A.Name));
                v.Show("note", (m.Flow.Live ? L("duel.freeze") + " " : "") + L("duel.reviewHelp"));
                v.Button("agree", L("menu.accept"), () => Advance(m, p, Stage.Invite));
            }
            else if (phase == Stage.Configure)
            {
                Configure(v, p, m, xpNotice);
            }
            else
            {
                var o = m.Terms;
                v.Show("context", L("setup.with", m.Other(x).Name));
                Banner(v, p, m.Arena, () => DrawMatch(m, true));
                v.On("box", "summary");
                v.Row(0, L("setup.weapon"), L("weapon." + o.Weapon));
                v.Row(1, L("setup.kit"), L("kit." + (int)o.Gear));
                v.Row(2, L("setup.mode"), L("mode." + (int)o.Mode));
                v.Row(3, L("setup.duration"), m.Flow.UsesRoundClock ? L("setup.roundClock") : L("setup.seconds", Flow.Fight));
                v.Row(4, L("setup.xp"), m.Flow.Xp == 0 ? L("setup.noXp") : $"{m.Flow.Xp} XP");
                if (preview) v.Show("note", L("duel.botConfirm"));
                else v.Button("fight", L("menu.accept"), () => Advance(m, p, Stage.Review));
            }
            if (!mine && phase is Stage.Invite or Stage.Review)
                v.Show("hint", L("duel.fallback"));
            else if (m.Flow.Live)
                v.Show("hint", L(phase == Stage.Invite ? "duel.cancelHelp" : "duel.frozen"));
            Paint(p, v);
        }
    }

    private void Vs(Screen v, Match m)
    {
        v.On("vs");
        foreach (var x in m.Sides)
        {
            var id = x == m.A ? "a" : "b";
            v.Text[id + "-name"] = x.Name;
            v.Text[id + "-team"] = x.Team == 2 ? L("player.t") : L("player.ct");
            if (x.Team == 2) v.On(id + "-team", "gold");
            v.Text[id + "-stat"] = x.Bot ? L("player.practice") : L("menu.winCount", Data(x.Id, x.Name).Wins);
        }
    }

    private void Configure(Screen v, CCSPlayerController p, Match m, string? xpNotice)
    {
        var o = m.Terms;
        v.On("box", "wide");
        v.On("setup");
        v.On("eye");
        v.Show("context", L("setup.with", m.B.Name));
        v.Text["map-info"] = MapKey + "  ·  " + L("arena.free", Free.Count(), Arenas.Length);
        if (m.Notice.Length > 0) v.Show("reason", m.Notice);
        else if (xpNotice != null) v.Show("reason", xpNotice);
        void Change(Options terms)
        {
            if (!terms.Valid) return;
            if (!m.ChooseAgain) m.Notice = "";
            m.Terms = terms;
            DrawMatch(m);
        }
        var chosen = Free.FirstOrDefault(a => a.Name == m.Choice);
        if (chosen != null) Picture(v, p, "hero", chosen, () => DrawMatch(m, true));
        else
        {
            if (m.ChooseAgain || !Free.Any()) v.On("hero", "blank");
            else { v.On("hero", "random"); v.On("random", "active"); }
        }
        v.Bind("random", !Free.Any() ? null : () => { m.ChooseAgain = false; m.Choice = null; Change(o); });
        m.MapPage = Math.Clamp(m.MapPage, 0, Math.Max(0, (Arenas.Length - 1) / 6));
        int index = 0;
        foreach (var a in Arenas.Skip(m.MapPage * 6).Take(6))
        {
            string key = "map" + index++;
            v.On(key);
            v.Text[key + "-name"] = a.Name;
            if (a.Picture is { } file) v.On(key, "pic-" + file);
            else v.On(key, "blank");
            if (!a.Ready || Occupied(a)) { v.On(key, "locked"); continue; }
            if (a == chosen) v.On(key, "active");
            v.Bind(key, () =>
            {
                if (Free.Contains(a)) { m.ChooseAgain = false; m.Choice = a.Name; Change(o); }
                else { m.Notice = L("arena.unavailable"); DrawMatch(m); }
            });
        }
        if (Arenas.Length > 6)
        {
            v.On("map-pages");
            v.Text["map-page"] = $"{m.MapPage + 1} / {(Arenas.Length + 5) / 6}";
            v.Bind("map-prev", m.MapPage == 0 ? null : () => { m.MapPage--; DrawMatch(m); });
            v.Bind("map-next", (m.MapPage + 1) * 6 >= Arenas.Length ? null : () => { m.MapPage++; DrawMatch(m); });
        }
        v.Text["kit-note"] = L("hint." + (int)o.Gear);
        v.Text["mode-note"] = o.Weapon == 3 ? L("setup.knifeHelp") :
            Options.Compatible(o.Weapon, Mode.NoScope) ? "" : L("setup.scopeHelp");
        void Choice(string key, bool active, Action? click)
        {
            if (active) v.On(key, "active");
            v.Bind(key, click);
        }
        foreach (int i in Enumerable.Range(0, Options.Names.Length))
            Choice("weapon" + i, o.Weapon == i, () => Change(o.WithWeapon(i)));
        foreach (var kit in Enum.GetValues<Kit>())
            Choice("kit" + (int)kit, o.Gear == kit, () => Change(o with { Gear = kit }));
        foreach (var mode in Enum.GetValues<Mode>())
            Choice("mode" + (int)mode, o.Mode == mode, !Options.Compatible(o.Weapon, mode) ? null : () => Change(o with { Mode = mode }));
        int? limit = m.Flow.XpRestricted ? 0 : StakeLimit(m);
        foreach (int amount in Flow.XpChoices)
        {
            string key = "xp" + amount;
            v.Text[key + "-text"] = amount == 0 ? L("setup.noXp") : amount.ToString();
            bool allowed = amount == 0 || limit == null || amount <= limit;
            Choice(key, amount == m.Flow.Xp, allowed ? () =>
            {
                if (amount > 0 && ApplyXpMinimum(m) != null) { DrawMatch(m); return; }
                if (!m.Flow.SelectXp(amount)) return;
                if (!m.ChooseAgain) m.Notice = "";
                DrawMatch(m);
            } : null);
        }
        v.Button("confirm", L("menu.accept"), m.ChooseAgain || !Free.Any() ? null : () => Advance(m, p, Stage.Configure));
    }
    private void Countdown(CCSPlayerController p, int number, string context, double until)
    {
        var v = new Screen(p, Access.Overlay, "") { Expires = until + 1 };
        v.Styles.Remove(("hud", "on"));
        v.On("count");
        if (number == 0) v.Show("go", L("duel.go"));
        else
        {
            v.Show("count" + number, number.ToString());
            v.Show("count-note", context);
        }
        Paint(p, v);
    }

    private void Overlay(CCSPlayerController p, string title, string hint, double until)
    {
        var v = new Screen(p, Access.Overlay, "") { Expires = until };
        v.Text["hud-title"] = title; v.Text["hud-note"] = hint;
        Paint(p, v);
    }
    private void Result(CCSPlayerController p, Match m, int? result)
    {
        var v = new Screen(p, Access.Result, L("duel.result")) { Expires = Now + 3 };
        v.On("box", "passive");
        v.On("banner");
        v.Text["arena-name"] = m.Arena.Name;
        if (m.Arena.Picture is { } file) v.On("cover", "pic-" + file);
        else v.On("cover", "blank");
        v.On("cover", "nozoom");
        v.On("result");
        if (result is 1 or -1) v.On("result", result > 0 ? "won" : "lost");
        v.Text["outcome"] = result switch
        {
            1 => L("duel.win"), -1 => L("duel.loss"), 0 => L("duel.draw"), _ => L("history.unscored")
        };
        var profile = Data(p);
        v.Text["change"] = m.Flow.Practice ? L("player.practice") : L("duel.stats", profile.Wins, profile.Losses);
        v.Text["total"] = L("duel.rival", m.Sides.First(x => x.Slot != p.Slot).Name);
        Paint(p, v);
    }
}
