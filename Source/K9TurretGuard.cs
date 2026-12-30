using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

/// <summary>
/// v1.0.2 turret guard (Harmony).
///
/// Field evidence (output_log 2026-12-30 08:49): summon at 08:55:50,
/// player dead at 08:55:52 with "killed by <self>" - powered auto
/// turrets credit their damage to the turret OWNER, and they open
/// fire on the dog (EntityEnemyAnimal subclass) the moment it is
/// released, with the owner in/near the line of fire. The dog's own
/// DamageEntity immunity cannot protect the owner.
///
/// This patch intercepts EntityAlive.DamageEntity (and any override
/// declared on EntityPlayer/EntityPlayerLocal) and blocks:
///  - damage to a player whose source entity is the player themself
///    (own powered turrets / traps) or a junk turret (EntityTurret),
///    while that player has a bonded K9 dog alive within 40m;
///  - damage to a K9 dog from anything that is not a zombie or a
///    wild hostile animal (second layer behind the entity override).
/// Side effect, documented in README: while your dog is near, your
/// own explosives/traps also cannot hurt you. Zombie/wild damage to
/// both dog and owner is untouched.
///
/// Harmony ships with the game (Mods/0_TFP_Harmony, 0Harmony.dll);
/// build.ps1 references it from there. Patch targets are found by
/// reflection so a renamed/removed override degrades to a log line
/// instead of a load failure.
/// </summary>
public static class K9TurretGuard
{
    private static float lastBlockLogTime = -100f;

    public static void Install()
    {
        Harmony harmony = new Harmony("com.maeda.k9germanshepherd.turretguard");
        MethodInfo prefix = typeof(K9TurretGuard).GetMethod(
            "DamageEntityPrefix", BindingFlags.Public | BindingFlags.Static);
        int patched = 0;
        Type[] types = new Type[]
        {
            typeof(EntityAlive), typeof(EntityPlayer), typeof(EntityPlayerLocal)
        };
        for (int i = 0; i < types.Length; i++)
        {
            MethodInfo target = types[i].GetMethod("DamageEntity",
                BindingFlags.Public | BindingFlags.Instance |
                BindingFlags.DeclaredOnly,
                null,
                new Type[] { typeof(DamageSource), typeof(int), typeof(bool), typeof(float) },
                null);
            if (target == null) continue;
            harmony.Patch(target, prefix: new HarmonyMethod(prefix));
            patched++;
            Log.Out("[K9] turret guard patched " + types[i].Name + ".DamageEntity");
        }
        Log.Out("[K9] turret guard installed, " + patched + " DamageEntity method(s) patched.");
    }

    private static void LogBlock(string what)
    {
        float now = Time.time;
        if (now - lastBlockLogTime < 5f) return;
        lastBlockLogTime = now;
        Log.Out("[K9] turret guard BLOCKED " + what);
    }

    public static bool DamageEntityPrefix(EntityAlive __instance,
        DamageSource _damageSource, ref int _strength)
    {
        try
        {
            if (__instance == null || _damageSource == null || _strength <= 0)
                return true;
            int attackerId = _damageSource.getEntityId();
            World world = __instance.world;
            Entity attacker = attackerId > 0 && world != null
                ? world.GetEntity(attackerId) : null;

            // Layer 2 for the dog itself.
            if (__instance is EntityK9Shepherd)
            {
                bool hostile = false;
                if (attacker != null && !(attacker is EntityK9Shepherd))
                {
                    string typeName = attacker.GetType().Name;
                    if (typeName.IndexOf("Zombie", StringComparison.OrdinalIgnoreCase) >= 0)
                        hostile = true;
                    else if (attacker is EntityEnemyAnimal)
                        hostile = true;
                }
                if (!hostile)
                {
                    LogBlock("damage to dog from " +
                        (attacker != null ? attacker.GetType().Name : "no-attacker source"));
                    _strength = 0;
                    return false;
                }
                return true;
            }

            // Protect the owner from their own turrets while the dog
            // is out: powered turrets report the owner as attacker,
            // junk turrets report themselves (EntityTurret).
            EntityPlayer player = __instance as EntityPlayer;
            if (player != null && world != null)
            {
                bool ownTurretFire = attackerId == player.entityId ||
                                     attacker is EntityTurret;
                if (ownTurretFire)
                {
                    EntityK9Shepherd dog = K9Manager.FindDogOf(
                        world, K9Manager.GetPersistentId(player), -1);
                    if (dog != null && dog.GetDistance(player) <= 40f)
                    {
                        LogBlock("own-turret damage to owner " + player.EntityName +
                            " (attackerId=" + attackerId + ", strength=" + _strength + ")");
                        _strength = 0;
                        return false;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning("[K9] turret guard error: " + ex.Message);
        }
        return true;
    }
}
