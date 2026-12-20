using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Extensions;
using Microsoft.Extensions.Logging;

namespace K4Duels;

// Snapshot values, never keep pointers into the weapon vector across RemoveWeapons().
internal sealed record SavedWeapon(string Name, int Clip, int Clip2, int[] Reserve, bool Silenced);
internal sealed record Loadout(SavedWeapon[] Weapons, ushort[] Ammo, int Armor, bool Helmet, bool Defuser)
{
    internal static Loadout Capture(CCSPlayerPawn pawn)
    {
        var ws = pawn.WeaponServices ?? throw new InvalidOperationException("No weapon services");
        var items = pawn.ItemServices?.As<CCSPlayer_ItemServices>() ?? throw new InvalidOperationException("No item services");
        var weapons = new List<SavedWeapon>();
        foreach (var handle in ws.MyWeapons)
        {
            if (handle.Value is not { IsValid: true } weapon) continue;
            // Several variants have the same designer name as their base gun.
            string name = (ItemDefinition)weapon.AttributeManager.Item.ItemDefinitionIndex switch
            {
                ItemDefinition.M4A1_S => "weapon_m4a1_silencer",
                ItemDefinition.USP_S => "weapon_usp_silencer",
                ItemDefinition.MP5_SD => "weapon_mp5sd",
                ItemDefinition.CZ75_AUTO => "weapon_cz75a",
                ItemDefinition.R8_REVOLVER => "weapon_revolver",
                _ => weapon.GetWeaponName() is { } n && n.StartsWith("weapon_", StringComparison.Ordinal) ? n : weapon.DesignerName
            };
            if (name.StartsWith("weapon_knife", StringComparison.Ordinal) || name == "weapon_bayonet")
                name = pawn.TeamNum == 2 ? "weapon_knife_t" : "weapon_knife";
            weapons.Add(new(name, weapon.Clip1, weapon.Clip2, weapon.ReserveAmmo.ToArray(), weapon.As<CCSWeaponBase>().SilencerOn));
        }
        return new(weapons.ToArray(), ws.Ammo.ToArray(), pawn.ArmorValue, items.HasHelmet, items.HasDefuser);
    }
}

public sealed partial class Plugin
{
    private static void StripArenaGear(CCSPlayerController player)
    {
        player.RemoveAllItemsOnNextRoundReset = true;
        player.RemoveWeapons();
        if (player.PlayerPawn.Value is not { IsValid: true } pawn) return;
        pawn.ArmorValue = 0;
        pawn.ResetArmorNextSpawn = true;
        if (pawn.ItemServices?.As<CCSPlayer_ItemServices>() is { } gear)
            gear.HasHelmet = gear.HasDefuser = false;
        Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_ArmorValue");
    }

    private void RestoreLive(Member member, CCSPlayerController player, bool keep, bool interrupted)
    {
        if (!Alive(player) || player.PlayerPawn.Value is not { IsValid: true } pawn ||
            pawn.EntityHandle.Raw != member.PawnHandle) return;
        if (!keep || player.TeamNum != member.Original || member.BeforeDuel is not { } saved)
        {
            StripArenaGear(player);
            return;
        }
        player.RemoveWeapons();
        foreach (var item in saved.Weapons)
        {
            // The next round assigns its own bomb. Only replace C4 when returning to the same round.
            if (item.Name == "weapon_c4" && (!interrupted || _bomb || Rules?.BombPlanted != false ||
                Utilities.FindAllEntitiesByDesignerName<CBasePlayerWeapon>("weapon_c4").Any(w => w.IsValid))) continue;
            try
            {
                var weapon = player.GiveNamedItem<CBasePlayerWeapon>(item.Name)
                    ?? throw new InvalidOperationException("GiveNamedItem returned null");
                weapon.Clip1 = item.Clip;
                weapon.Clip2 = item.Clip2;
                item.Reserve.CopyTo(weapon.ReserveAmmo);
                if (item.Name is "weapon_m4a1_silencer" or "weapon_usp_silencer")
                {
                    weapon.As<CCSWeaponBase>().SilencerOn = item.Silenced;
                    Utilities.SetStateChanged(weapon, "CCSWeaponBase", "m_bSilencerOn");
                }
                Utilities.SetStateChanged(weapon, "CBasePlayerWeapon", "m_iClip1");
                Utilities.SetStateChanged(weapon, "CBasePlayerWeapon", "m_pReserveAmmo");
            }
            catch (Exception ex) { Logger.LogError(ex, "Cannot restore {Weapon} for {Id}", item.Name, member.Id); }
        }
        // Grenades such as a pair of flashes can share one weapon entity.
        if (pawn.WeaponServices is { } services)
        {
            saved.Ammo.CopyTo(services.Ammo);
            Utilities.SetStateChanged(pawn, "CBasePlayerPawn", "m_pWeaponServices");
        }
        if (pawn.ItemServices?.As<CCSPlayer_ItemServices>() is { } gear)
        {
            gear.HasHelmet = saved.Helmet;
            gear.HasDefuser = saved.Defuser;
        }
        pawn.ArmorValue = saved.Armor;
        Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_ArmorValue");
    }

    private void RemoveDropped(Match match)
    {
        if (match.Issued.Count == 0) return;
        // round_end can precede CS2 releasing a dead player's weapon handles.
        ClearUnowned(match);
        Server.NextFrame(() => ClearUnowned(match));
    }

    private void ClearUnowned(Match match)
    {
        foreach (var handle in match.Issued)
        {
            try
            {
                if (handle.Value is { IsValid: true } item && !item.OwnerEntity.IsValid) item.Remove();
            }
            catch (Exception ex) { Logger.LogError(ex, "Cannot remove dropped duel weapon"); }
        }
    }
}
