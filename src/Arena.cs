using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using Microsoft.Extensions.Logging;
using V3 = System.Numerics.Vector3;

namespace K4Duels;

public sealed partial class Plugin
{
    private readonly HashSet<int> _silent = [];
    private static Point? Position(CCSPlayerController p)
    {
        if (p.PlayerPawn.Value is not { IsValid: true, AbsOrigin: { } pos } || !Alive(p)) return null;
        return new(pos.X, pos.Y, pos.Z, 0, 0);
    }
    private static void Warp(CCSPlayerPawn pawn, Point point) =>
        pawn.Teleport(new V3(point.X, point.Y, point.Z + 1), null, V3.Zero);

    private static bool Wall(CCSPlayerPawn pawn)
    {
        if (pawn.AbsOrigin is not { } pos) return false;
        float pitch = pawn.EyeAngles.X * MathF.PI / 180, yaw = pawn.EyeAngles.Y * MathF.PI / 180;
        float distance = 48;
        var start = new Vector(pos.X, pos.Y, pos.Z + pawn.ViewOffset.Z);
        var end = new Vector(start.X + distance * MathF.Cos(yaw) * MathF.Cos(pitch), start.Y + distance * MathF.Sin(yaw) * MathF.Cos(pitch), start.Z - distance * MathF.Sin(pitch));
        var trace = Trace.TraceEndShape(start, end, pawn, new TraceOptions { InteractsWith = (Contents)0x2C3011 });
        if (trace.Fraction is <= 0 or >= 1 || Math.Abs(trace.Normal.Z) > .45f) return false;
        var hit = trace.HitEntity();
        return hit.Handle == IntPtr.Zero || hit.Index == 0 || hit.DesignerName is "worldspawn" or "func_wall" or "func_brush";
    }

    private bool NoDuel => _matches.Count == 0 && _parked.Count == 0;
    private bool Temporary(CCSPlayerController? p) => p is { IsValid: true } &&
        (_parked.ContainsKey(p.Slot) || MatchOf(p.Slot)?.Find(p.Slot)?.Temporary == true);
    private HookResult Shot(EventWeaponFire e, GameEventInfo _)
    {
        string weapon = e.Weapon;
        bool knife = weapon.Contains("knife", StringComparison.OrdinalIgnoreCase) || weapon.Contains("bayonet", StringComparison.OrdinalIgnoreCase);
        if (!knife && NoDuel && _hits.Count == 0) return HookResult.Continue; // almost every shot
        var p = e.Userid;
        if (Temporary(p)) { e.Set("userid", -1); return HookResult.Continue; }
        if (!Human(p) || MatchOf(p!.Slot) != null || _ended) return HookResult.Continue;
        int slot = p!.Slot;
        if (!knife)
        {
            _hits.Remove(slot); return HookResult.Continue;
        }
        if (!Free.Any() || LastEnemy(p) is not { } other || !RoundOK(true, other.IsBot) || p.PlayerPawn.Value is not { } pawn)
        {
            _hits.Remove(slot); return HookResult.Continue;
        }
        if (!_hits.TryGetValue(slot, out var seq)) _hits[slot] = seq = new Hits();
        if (seq.Add(Wall(pawn), Now)) Invite(p, other, true);
        else if (seq.Count > 0 && Data(p).Tips) p.PrintToCenter(L("duel.tip", seq.Count));
        return HookResult.Continue;
    }

    private void Freeze(Member x, bool on)
    {
        if (!on && !x.Locked) return;
        if (x.Player?.PlayerPawn.Value is not { IsValid: true } pawn) return;
        const uint frozen = (uint)PlayerFlags.FL_FROZEN;
        if (on)
        {
            if (!x.Locked)
            {
                x.WasFrozen = (pawn.Flags & frozen) != 0;
                x.Move = pawn.MoveType; x.Actual = pawn.ActualMoveType;
                x.PawnHandle = pawn.EntityHandle.Raw; x.Locked = true;
            }
            if (pawn.EntityHandle.Raw != x.PawnHandle) return;
            if (pawn.WeaponServices is { } ws) ws.As<CCSPlayer_WeaponServices>().NextAttack = Server.CurrentTime + .5f;
            bool lockView = x.WasFrozen || !_settings.FreeLookBeforeStart || _parked.ContainsKey(x.Slot);
            if (((pawn.Flags & frozen) != 0) == lockView && pawn.MoveType == MoveType_t.MOVETYPE_NONE &&
                pawn.ActualMoveType == MoveType_t.MOVETYPE_NONE) return;
            if (lockView) pawn.Flags |= frozen;
            else pawn.Flags &= ~frozen;
            pawn.MoveType = pawn.ActualMoveType = MoveType_t.MOVETYPE_NONE;
        }
        else
        {
            x.Locked = false;
            if (pawn.EntityHandle.Raw != x.PawnHandle) return;
            if (!x.WasFrozen) pawn.Flags &= ~frozen;
            pawn.MoveType = x.Move;
            pawn.ActualMoveType = x.Actual;
            if (pawn.WeaponServices is { } ws) ws.As<CCSPlayer_WeaponServices>().NextAttack = Server.CurrentTime;
        }
        Utilities.SetStateChanged(pawn, "CBaseEntity", "m_MoveType");
        Utilities.SetStateChanged(pawn, "CBaseEntity", "m_fFlags");
    }

    private static void EnsureFightTime(Match m, double countdown)
    {
        var proxy = Proxy ?? throw new InvalidOperationException("No game rules proxy");
        var g = proxy.GameRules!;
        if (g.WarmupPeriod || g.GameRestart || g.RoundWinStatus != 0) return;
        int extra = Flow.ExtraSeconds(g.RoundStartTime + g.RoundTime - Now, countdown);
        if (extra == 0) return;
        if (m.PreviousClock == null || g.RoundTime != m.ExtendedClock) m.PreviousClock = g.RoundTime;
        m.ExtendedClock = g.RoundTime += extra;
        Utilities.SetStateChanged(proxy, "CCSGameRulesProxy", "m_pGameRules");
    }
    private static void RestoreClock(Match m)
    {
        if (m.PreviousClock is not int old || Proxy is not { } proxy || proxy.GameRules is not { } rules || rules.RoundTime != m.ExtendedClock) return;
        rules.RoundTime = old;
        Utilities.SetStateChanged(proxy, "CCSGameRulesProxy", "m_pGameRules");
    }

    private void Prepare(Match m)
    {
        m.Preparing = true;
        try
        {
            if (m.Flow.Live)
            {
                // This pair also counts as the two real teams when other arenas are active.
                ObserveMapPlayers();
                foreach (var x in m.Sides)
                    x.BeforeDuel = Loadout.Capture(x.Player?.PlayerPawn.Value ?? throw new InvalidOperationException("Missing live pawn"));
                EnsureFightTime(m, Math.Max(0, m.Flow.Until - Now));
            }
            else
            {
                _round.HasArena = true;
                ObserveMapPlayers();
            }
            foreach (var x in m.Sides)
            {
                var p = x.Player!;
                if (!m.Flow.Live)
                {
                    CaptureStats(x, p);
                    x.Temporary = true;
                    if (x.Original == 1) p.ChangeTeam((CsTeam)x.Team);
                    if (!Alive(p)) p.Respawn();
                    if (x.Original is 2 or 3) RestoreMoney(x, p);
                }
                if (Alive(p) && p.TeamNum == x.Team)
                {
                    Freeze(x, true);
                    Warp(p.PlayerPawn.Value!, m.Arena.For(x.Team));
                    x.Warped = true;
                }
            }
            if (m.Sides.All(x => x.Warped)) StartRestart(m);
            m.ReadyAt = Now + .25;
        }
        finally { m.Preparing = false; }
    }

    private static void CaptureStats(Member x, CCSPlayerController p)
    {
        x.Cash = new ArenaCash(p.InGameMoneyServices?.Account ?? 0);
        x.Score = p.Score;
        if (p.ActionTrackingServices?.MatchStats is { } stats)
        {
            x.Kills = stats.Kills; x.Deaths = stats.Deaths; x.Damage = stats.Damage; x.Headshots = stats.HeadShotKills;
        }
    }

    private void Restore(Member x, CCSPlayerController p, bool park)
    {
        if (x.GearChanged) p.RemoveAllItemsOnNextRoundReset = true;
        if (x.Original == 1)
        {
            _silent.Add(p.Slot);
            try
            {
                if (Alive(p)) StripArenaGear(p);
            }
            finally
            {
                try { if (p.Team != CsTeam.Spectator) p.ChangeTeam(CsTeam.Spectator); }
                finally { _silent.Remove(p.Slot); }
            }
        }
        else if (Alive(p) && park)
        {
            // A new round will replace the pawn. Avoid a technical death during the break.
            _parked[p.Slot] = x;
            WatchParked();
            Freeze(x, true);
            StripArenaGear(p);
        }
        else if (Alive(p))
        {
            StripArenaGear(p);
            _silent.Add(p.Slot);
            try { p.CommitSuicide(false, true); }
            finally { _silent.Remove(p.Slot); }
        }
        RestoreStats(x, p);
    }

    private static void CaptureRoundAward(Match match, bool arenaDeath = false)
    {
        foreach (var member in match.Sides)
        {
            if (member.Original is not (2 or 3) || member.Player is not { InGameMoneyServices: { } money } p ||
                p.PlayerPawn.Raw != member.PawnHandle) continue;
            if (arenaDeath) member.Cash.OnDeath(money.Account);
            else member.Cash.OnRoundEnd(money.Account);
        }
    }

    private static void RestoreMoney(Member x, CCSPlayerController p)
    {
        if (p.InGameMoneyServices is not { } money || money.Account == x.Cash.Balance) return;
        money.Account = x.Cash.Balance;
        Utilities.SetStateChanged(p, "CCSPlayerController", "m_pInGameMoneyServices");
    }

    private static void RestoreStats(Member x, CCSPlayerController p)
    {
        RestoreMoney(x, p);
        if (p.ActionTrackingServices?.MatchStats is { } stats)
        {
            stats.Kills = x.Kills; stats.Deaths = x.Deaths; stats.Damage = x.Damage; stats.HeadShotKills = x.Headshots;
            Utilities.SetStateChanged(p, "CCSPlayerController", "m_pActionTrackingServices");
        }
        p.Score = x.Score;
        Utilities.SetStateChanged(p, "CCSPlayerController", "m_iScore");
    }

    private static void Equipment(CCSPlayerController p, CCSPlayerPawn pawn, Match m)
    {
        var o = m.Terms;
        void Give(string item)
        {
            var weapon = p.GiveNamedItem<CBasePlayerWeapon>("weapon_" + item)
                ?? throw new InvalidOperationException($"Failed to give {item}");
            m.Issued.Add(new CHandle<CBasePlayerWeapon>(weapon.EntityHandle.Raw));
        }
        var member = m.Find(p.Slot)!;
        if (!m.Flow.Live)
        {
            p.RemoveAllItemsOnNextRoundReset = true;
            // Undo any cash granted by the temporary respawn before the round pays out.
            if (member.Original is 2 or 3) RestoreMoney(member, p);
        }
        member.GearChanged = true;
        p.RemoveWeapons();
        bool armor = o.Gear is Kit.Full or Kit.Helmet or Kit.Vest;
        pawn.ArmorValue = armor ? 100 : 0;
        if (pawn.ItemServices is { } items)
        {
            var gear = items.As<CCSPlayer_ItemServices>();
            gear.HasHelmet = o.Gear is Kit.Full or Kit.Helmet;
            gear.HasDefuser = false;
        }
        pawn.Health = o.Mode == Mode.OneHP ? 1 : 100;
        pawn.GunGameImmunity = false;
        Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_ArmorValue");
        Utilities.SetStateChanged(pawn, "CBaseEntity", "m_iHealth");
        Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_bGunGameImmunity");
        Give(Options.Items[o.Weapon]);
        if (o.Gear is Kit.Grenades or Kit.Full)
        {
            Give("hegrenade");
            Give("flashbang");
            Give("smokegrenade");
        }
        if (pawn.WeaponServices is { } ws)
        {
            member.PickupBlocked = ws.PreventWeaponPickup;
            ws.PreventWeaponPickup = true;
        }
    }

    private static bool Outside(Point p, Arena a, int margin)
    {
        var t = a.T!; var ct = a.CT!;
        var midpoint = new Point((t.X + ct.X) / 2, (t.Y + ct.Y) / 2, (t.Z + ct.Z) / 2, 0, 0);
        return p.Distance(midpoint) > t.Distance(ct) / 2 + margin;
    }
    private bool Play(Match m)
    {
        if (m.Victim is { } victim)
        {
            Finish(m, m.Other(victim), "", true); return false;
        }
        if (Now < m.ReadyAt) return true;
        foreach (var x in m.Sides)
        {
            var p = x.Player;
            if (p == null || p.TeamNum != x.Team || !Alive(p) || p.PlayerPawn.Value is not { } pawn)
            {
                if (!m.Equipped && x.Original == 1 && !x.RetriedSpawn && p?.TeamNum == x.Team &&
                    !Alive(p) && p.PlayerPawn.Value is { IsValid: true })
                {
                    x.RetriedSpawn = true;
                    p.Respawn();
                }
                if (!m.Equipped && Now < m.ReadyAt + 1) return true;
                Finish(m, null, L("chat.interrupted")); return false;
            }
            if ((m.Equipped || x.Locked) && pawn.EntityHandle.Raw != x.PawnHandle)
            {
                if (!m.Equipped && x.Temporary) x.Locked = false;
                else { Finish(m, null, L("chat.respawn")); return false; }
            }
        }
        if (!m.StakeChecked)
        {
            if (m.Flow.Xp > 0) ApplyXpMinimum(m);
            m.StakeChecked = true;
            if (ReserveStake(m) is { } why) { Finish(m, null, why); return false; }
            if (m.StakeReserved)
                foreach (var x in m.Sides)
                    if (x.Player is { } p) Tell(p, L("chat.stakeHeld", m.Flow.Xp));
        }
        foreach (var x in m.Sides)
        {
            var p = x.Player!;
            var pawn = p.PlayerPawn.Value!;
            if (!m.Equipped)
            {
                Freeze(x, true); Warp(pawn, m.Arena.For(x.Team));
                x.Warped = true;
                Equipment(p, pawn, m);
            }
            if (m.Flow.Frozen) Freeze(x, true);
            if (Position(p) is { } pos && Outside(pos, m.Arena, Math.Clamp(_settings.ArenaMargin, 100, 3000))) Warp(pawn, m.Arena.For(x.Team));
            if (m.Terms.Mode == Mode.NoScope && pawn.WeaponServices?.ActiveWeapon.Value is { } w && w.DesignerName is "weapon_awp" or "weapon_ssg08")
            {
                w.NextSecondaryAttackTick = Server.TickCount + 16;
                Utilities.SetStateChanged(w, "CBasePlayerWeapon", "m_nNextSecondaryAttackTick");
            }
        }
        if (!m.Teleported) StartRestart(m);
        m.Equipped = true;
        if (m.Flow.Begin(Now))
        {
            if (m.Flow.Live) EnsureFightTime(m, 0);
            foreach (var x in m.Sides) Freeze(x, false);
            AnnounceStart(m);
            DrawMatch(m);
        }
        if (m.Flow.IsRoundFight)
        {
            // Normally CS2 ends a defuse map with TargetSaved. Only supply a
            // fallback if the engine did not finish after the actual round clock ran out.
            if (!_ended && !m.TimeoutRequested && Rules is { RoundWinStatus: 0, GamePaused: false,
                GameRestart: false, LoadingRoundBackupData: false, TargetBombed: false, BombDefused: false } rules &&
                TimeExpired(rules) && Now >= rules.RoundStartTime + rules.RoundTime + .25)
            {
                m.TimeoutRequested = true;
                if (!Enabled("mp_ignore_round_win_conditions"))
                    EndRoundWithCredit(3);
                if (!_ended && rules.RoundWinStatus == 0) Finish(m, null, L("chat.interrupted"));
            }
            return _matches.Contains(m);
        }
        if (m.Flow.Stage == Stage.Fighting && Now >= m.Flow.Until)
        {
            int a = m.A.Player!.PlayerPawn.Value!.Health, b = m.B.Player!.PlayerPawn.Value!.Health;
            var winner = m.Flow.TimeoutResult(_settings.LiveTimeoutResult, m.A.Team, a, b) switch
            {
                > 0 => m.A, < 0 => m.B, _ => null
            };
            bool scored = m.Flow.ScoreTimeout(a == b);
            Finish(m, winner, L("chat.timeout"), scored, expiredWithoutResult: !scored, timeout: true);
            if (m.Flow.Live && !_ended) EndRoundWithCredit(winner?.Team);
            return false;
        }
        return true;
    }

    // Separate damage and flash effects, but keep the fighters visible to observers.
    private Match? Isolated(int slot) => MatchOf(slot) is { Flow.Live: false, Flow.Committed: true } m ? m : null;

    // CSS calls this listener every tick, also when there is nothing to do: have it only while somebody is parked.
    private bool _transmits;
    private void WatchParked()
    {
        if (_transmits == (_parked.Count > 0)) return;
        _transmits = !_transmits;
        if (_transmits) RegisterListener<Listeners.CheckTransmit>(Transmit);
        else RemoveListener<Listeners.CheckTransmit>(Transmit);
    }
    private void Transmit(CCheckTransmitInfoList list)
    {
        foreach (var member in _parked.Values)
        {
            if (member.Player?.PlayerPawn.Value is not { IsValid: true } pawn || pawn.EntityHandle.Raw != member.PawnHandle) continue;
            foreach (var (data, viewer) in list)
                if (viewer is { IsValid: true } && viewer.Slot != member.Slot) data.TransmitEntities.Remove(pawn);
        }
    }

    private HookResult Blind(EventPlayerBlind e, GameEventInfo info)
    {
        if (_matches.Count == 0 || e.Userid is not { IsValid: true } p || e.Attacker is not { IsValid: true } a ||
            Isolated(p.Slot) == Isolated(a.Slot)) return HookResult.Continue;
        if (p.PlayerPawn.Value is { IsValid: true } pawn)
        {
            pawn.FlashDuration = 0;
            Utilities.SetStateChanged(pawn, "CCSPlayerPawnBase", "m_flFlashDuration");
        }
        return HookResult.Stop;
    }

    private HookResult Damage(CCSPlayerPawn victim, CTakeDamageInfo info)
    {
        if (_round.AnyProtected && _round.Protected(victim.EntityHandle.Raw)) return HookResult.Handled;
        if (_cleaning || _matches.Count == 0 && !_protectedBreak) return HookResult.Continue;
        var from = info.Attacker.Value;
        var victimSlot = victim.Controller.Value?.As<CCSPlayerController>().Slot;
        var attackerSlot = from is { IsValid: true, DesignerName: "player" }
            ? from.As<CCSPlayerPawn>().Controller.Value?.As<CCSPlayerController>().Slot : null;
        var dest = victimSlot is int v ? MatchOf(v) : null;
        var source = attackerSlot is int a ? MatchOf(a) : null;
        if (_protectedBreak && dest == null) return HookResult.Handled;
        if (dest?.Flow.Stage == Stage.Invite) dest = null;
        if (source?.Flow.Stage == Stage.Invite) source = null;
        if (dest != source) return HookResult.Handled;
        if (dest is not { } m) return HookResult.Continue;
        if (m.Victim != null || m.Flow.Stage != Stage.Fighting || Now >= m.Flow.Until ||
            m.Flow.IsRoundFight && Rules is { } rules && (rules.RoundWinStatus != 0 || TimeExpired(rules)))
            return HookResult.Handled;
        var pawn = from!.As<CCSPlayerPawn>();
        if (info.Inflictor.Value?.Index == from.Index && pawn.WeaponServices?.ActiveWeapon.Value is { } held &&
            !m.Issued.Any(w => w.Raw == held.EntityHandle.Raw)) return HookResult.Handled;
        if (m.Terms.Mode == Mode.Head)
        {
            // In CS2 the current shot's trace and the schema field are separate sources.
            var bits = info.BitsDamageType;
            if ((bits & (DamageTypes_t.DMG_BULLET | DamageTypes_t.DMG_BUCKSHOT | DamageTypes_t.DMG_HEADSHOT)) == 0)
                return HookResult.Handled;
            bool? traceHead = info.GetHitGroup() switch
            {
                HitGroup_t.HITGROUP_HEAD => true,
                HitGroup_t.HITGROUP_INVALID or HitGroup_t.HITGROUP_GENERIC => null,
                _ => false
            };
            if (!Options.Headshot(traceHead, info.HitGroupId == HitGroup_t.HITGROUP_HEAD,
                    (bits & DamageTypes_t.DMG_HEADSHOT) != 0)) return HookResult.Handled;
        }
        if (m.Terms.Mode == Mode.NoScope && pawn.IsScoped) return HookResult.Handled;
        return HookResult.Continue;
    }
    private HookResult Death(EventPlayerDeath e, GameEventInfo info)
    {
        if (e.Userid is not { IsValid: true } p) return HookResult.Continue;
        _hits.Remove(p.Slot);
        if (_silent.Contains(p.Slot)) return LocalDeath(e, info);
        if (MatchOf(p.Slot) is not { } m || m.Find(p.Slot) is not { } dead || m.Preparing) return HookResult.Continue;
        if (m.Flow.Stage == Stage.Fighting)
        {
            if (!m.Flow.Live && m.Victim == null) CaptureRoundAward(m, arenaDeath: true);
            m.Victim ??= dead;
            m.KilledAt ??= Now;
        }
        else if (!m.Flow.Committed) Finish(m, null, L("chat.death"));
        bool isolated = m.Flow.Committed && !m.Flow.Live;
        return isolated ? LocalDeath(e, info) : HookResult.Continue;
    }

    // CSS 381 still dispatches the copied event to post handlers after Stop.
    // Keep technical deaths and the isolated arena out of K4's normal kill rewards.
    private static HookResult LocalDeath(EventPlayerDeath e, GameEventInfo info)
    {
        info.DontBroadcast = true;
        e.Set("userid", -1);
        e.Set("attacker", -1);
        e.Set("assister", -1);
        return HookResult.Stop;
    }
}
