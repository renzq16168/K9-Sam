using System;
using System.Collections.Generic;
using System.Reflection;
using Platform;
using UnityEngine;

/// <summary>
/// Shared helpers: finding dogs/players, persistent player id, notices.
/// </summary>
public static class K9Manager
{
    public const string DogEntityClassName = "animalK9Shepherd";

    public static List<EntityPlayer> GetOnlinePlayers(World world)
    {
        List<EntityPlayer> result = new List<EntityPlayer>();
        if (world == null || world.Entities == null || world.Entities.dict == null)
            return result;
        foreach (KeyValuePair<int, Entity> pair in world.Entities.dict)
        {
            EntityPlayer player = pair.Value as EntityPlayer;
            if (player != null) result.Add(player);
        }
        return result;
    }

    public static List<EntityK9Shepherd> GetAllDogs(World world)
    {
        List<EntityK9Shepherd> result = new List<EntityK9Shepherd>();
        if (world == null || world.Entities == null || world.Entities.dict == null)
            return result;
        foreach (KeyValuePair<int, Entity> pair in world.Entities.dict)
        {
            EntityK9Shepherd dog = pair.Value as EntityK9Shepherd;
            if (dog != null && !dog.IsDead()) result.Add(dog);
        }
        return result;
    }

    public static EntityK9Shepherd FindDogOf(World world, string ownerPersistentId, int excludeEntityId)
    {
        if (string.IsNullOrEmpty(ownerPersistentId)) return null;
        List<EntityK9Shepherd> dogs = GetAllDogs(world);
        for (int i = 0; i < dogs.Count; i++)
        {
            if (dogs[i].entityId == excludeEntityId) continue;
            if (dogs[i].OwnerPersistentId == ownerPersistentId) return dogs[i];
        }
        return null;
    }

    /// <summary>
    /// Stable per-player id that survives reconnects (entity ids do not).
    /// V3.x exposes the platform user identifier on the player through
    /// several shapes depending on build; probe them by reflection so a
    /// renamed member degrades to a name-based id instead of a compile
    /// error on the user's machine. Candidates, in order:
    ///   player.PlatformId / player.UserIdentifier / player.playerId
    ///   GameManager persistent player list lookup by entity id.
    /// The diagnostic command `k9 diag` prints what resolved.
    /// </summary>
    public static string GetPersistentId(EntityPlayer player)
    {
        if (player == null) return "";
        if (player is EntityPlayerLocal)
        {
            try
            {
                PlatformUserIdentifierAbs localId = PlatformManager.InternalLocalUserIdentifier;
                if (localId != null && !string.IsNullOrEmpty(localId.ToString()))
                    return localId.ToString();
            }
            catch (Exception) { }
        }
        string[] candidates = new string[]
        {
            "PlatformId", "UserIdentifier", "platformId", "userIdentifier",
            "PlayerId", "playerId", "SteamId", "steamId"
        };
        Type type = player.GetType();
        for (int i = 0; i < candidates.Length; i++)
        {
            try
            {
                PropertyInfo prop = type.GetProperty(candidates[i],
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object value = null;
                if (prop != null) value = prop.GetValue(player, null);
                if (value == null)
                {
                    FieldInfo field = type.GetField(candidates[i],
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (field != null) value = field.GetValue(player);
                }
                if (value != null)
                {
                    string text = value.ToString();
                    if (!string.IsNullOrEmpty(text) && text != "0")
                        return text;
                }
            }
            catch (Exception) { }
        }
        // Last resort: character name. Stable enough for single player;
        // documented as a fallback in the README.
        return "name:" + player.EntityName;
    }

    public static void Notify(EntityPlayer player, string message)
    {
        // v0.2.1: the old XUi.currentToolTip route does not exist in
        // V3.5 (compile error CS1061 on the user's machine), and the
        // GameManager.ShowTooltip signature changed across versions
        // (2-arg form reported MissingMethodException on newer builds,
        // a 4-arg form is quoted from vanilla elsewhere). So: probe
        // ShowTooltip by reflection at runtime (any overload whose
        // first parameter accepts EntityPlayerLocal and second is a
        // string; remaining string/bool parameters get ""/false),
        // and always fall back to Log.Out + console output, which are
        // compile-safe. No invented API is referenced at compile time.
        Log.Out("[K9] " + message);
        try
        {
            EntityPlayerLocal local = player as EntityPlayerLocal;
            if (local != null)
                TryShowTooltip(local, message);
        }
        catch (Exception) { }
        try
        {
            SingletonMonoBehaviour<SdtdConsole>.Instance.Output("[K9] " + message);
        }
        catch (Exception) { }
    }

    private static void TryShowTooltip(EntityPlayerLocal local, string message)
    {
        MethodInfo[] methods = typeof(GameManager).GetMethods(
            BindingFlags.Public | BindingFlags.Static);
        for (int i = 0; i < methods.Length; i++)
        {
            if (methods[i].Name != "ShowTooltip") continue;
            ParameterInfo[] ps = methods[i].GetParameters();
            if (ps.Length < 2) continue;
            if (!ps[0].ParameterType.IsAssignableFrom(typeof(EntityPlayerLocal))) continue;
            if (ps[1].ParameterType != typeof(string)) continue;
            object[] args = new object[ps.Length];
            args[0] = local;
            args[1] = message;
            bool fillable = true;
            for (int j = 2; j < ps.Length; j++)
            {
                if (ps[j].ParameterType == typeof(string)) args[j] = "";
                else if (ps[j].ParameterType == typeof(bool)) args[j] = false;
                else if (ps[j].HasDefaultValue) args[j] = ps[j].DefaultValue;
                else { fillable = false; break; }
            }
            if (!fillable) continue;
            methods[i].Invoke(null, args);
            return;
        }
    }

    /// <summary>
    /// Resolve the dog entity class id by name.
    /// v1.0.0 field bug: this used EntityClass.FromString and treated
    /// any negative result as "not found". Entity class ids are
    /// hash-based and can legitimately be negative (public V3.2
    /// summon-pet modlet documented the identical bug after
    /// decompiling EntityClass.GetId: it returns -1 only when the
    /// name is not registered, otherwise the real hash id, which
    /// may be negative). animalK9Shepherd's id is negative, so every
    /// summon was rejected as "Entity class not found" even though
    /// entityclasses.xml loaded cleanly. Correct API:
    /// EntityClass.GetId(name), not-found sentinel is exactly -1.
    /// Fallback: scan the registry (EntityClass.list.Dict) matching
    /// entityClassName case-insensitively, in case GetId changes.
    /// </summary>
    public static int ResolveDogClassId()
    {
        int classId = EntityClass.GetId(DogEntityClassName);
        if (classId != -1) return classId;
        return ScanRegistryForClassId(DogEntityClassName);
    }

    private static System.Collections.IDictionary GetEntityClassRegistry()
    {
        // Reflection on purpose: the registry shape (EntityClass.list
        // with a .Dict of id -> EntityClass) is evidenced by SCore
        // unit-test code, but probing keeps a rename from becoming a
        // compile error on the user's machine.
        try
        {
            FieldInfo listField = typeof(EntityClass).GetField("list",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            object list = (listField != null) ? listField.GetValue(null) : null;
            if (list == null)
            {
                PropertyInfo listProp = typeof(EntityClass).GetProperty("list",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (listProp != null) list = listProp.GetValue(null, null);
            }
            if (list == null) return null;
            System.Collections.IDictionary dict = list as System.Collections.IDictionary;
            if (dict != null) return dict;
            PropertyInfo dictProp = list.GetType().GetProperty("Dict",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (dictProp != null)
                return dictProp.GetValue(list, null) as System.Collections.IDictionary;
            FieldInfo dictField = list.GetType().GetField("Dict",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (dictField != null)
                return dictField.GetValue(list) as System.Collections.IDictionary;
        }
        catch (Exception) { }
        return null;
    }

    private static string GetEntityClassName(object entityClass)
    {
        if (entityClass == null) return "";
        try
        {
            FieldInfo f = entityClass.GetType().GetField("entityClassName",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f != null)
            {
                object v = f.GetValue(entityClass);
                if (v != null) return v.ToString();
            }
            PropertyInfo p = entityClass.GetType().GetProperty("entityClassName",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (p != null)
            {
                object v = p.GetValue(entityClass, null);
                if (v != null) return v.ToString();
            }
        }
        catch (Exception) { }
        return "";
    }

    private static int ScanRegistryForClassId(string className)
    {
        System.Collections.IDictionary registry = GetEntityClassRegistry();
        if (registry == null) return -1;
        foreach (System.Collections.DictionaryEntry entry in registry)
        {
            string name = GetEntityClassName(entry.Value);
            if (string.Equals(name, className, StringComparison.OrdinalIgnoreCase))
            {
                try { return Convert.ToInt32(entry.Key); }
                catch (Exception) { return -1; }
            }
        }
        return -1;
    }

    /// <summary>Diagnostic: registry size + every class name containing K9.</summary>
    public static string DescribeEntityRegistry()
    {
        System.Collections.IDictionary registry = GetEntityClassRegistry();
        if (registry == null)
            return "entity class registry unreachable via EntityClass.list";
        List<string> k9Names = new List<string>();
        foreach (System.Collections.DictionaryEntry entry in registry)
        {
            string name = GetEntityClassName(entry.Value);
            if (name.IndexOf("K9", StringComparison.OrdinalIgnoreCase) >= 0)
                k9Names.Add(name + " (id=" + entry.Key + ")");
        }
        return "entity classes registered=" + registry.Count +
               ", K9 classes=[" + string.Join(", ", k9Names.ToArray()) + "]";
    }

    /// <summary>
    /// v1.4.0 crosshair-order classification. Only zombies and wild
    /// hostile animals may be ordered attacked; players, traders /
    /// NPCs and peaceful animals are refused. Uses the same type
    /// evidence as the damage filter (type name contains "Zombie",
    /// EntityEnemyAnimal = wild hostile animal) plus name checks
    /// for trader/NPC, since no trader base class is evidenced in
    /// our sources and inventing one risks a compile error.
    /// </summary>
    public static string ClassifyTarget(EntityAlive target, EntityK9Shepherd dog)
    {
        if (target == null) return "other";
        if (target is EntityK9Shepherd) return "dog";
        if (target is EntityPlayer) return "player";
        string typeName = target.GetType().Name;
        if (typeName.IndexOf("Trader", StringComparison.OrdinalIgnoreCase) >= 0 ||
            typeName.IndexOf("NPC", StringComparison.OrdinalIgnoreCase) >= 0)
            return "trader";
        if (typeName.IndexOf("Zombie", StringComparison.OrdinalIgnoreCase) >= 0)
            return "zombie";
        if (target is EntityEnemyAnimal) return "hostileAnimal";
        if (typeName.IndexOf("Animal", StringComparison.OrdinalIgnoreCase) >= 0)
            return "peacefulAnimal";
        return "other";
    }

    // ---- v1.4.0 vehicle probe (reflection, degrade honestly) ----
    // No vehicle API is evidenced in our sources, so probe the
    // player object for a member whose name says vehicle/attached/
    // riding. Result: 1 = in vehicle, 0 = not, -1 = inconclusive
    // (caller falls back to the distance-teleport leash and says so
    // in the log). The member is cached after the first probe.
    private static bool vehicleProbeDone;
    private static MemberInfo vehicleMember;
    private static string vehicleMemberDesc = "not probed yet";

    public static int ProbeOwnerVehicle(EntityPlayer owner, out string desc)
    {
        desc = vehicleMemberDesc;
        if (owner == null) return -1;
        try
        {
            if (!vehicleProbeDone)
            {
                vehicleProbeDone = true;
                vehicleMember = FindVehicleMember(owner.GetType());
                vehicleMemberDesc = (vehicleMember != null)
                    ? owner.GetType().Name + "." + vehicleMember.Name
                    : "no vehicle/attached/riding member on " + owner.GetType().Name;
                desc = vehicleMemberDesc;
                Log.Out("[K9] vehicle probe member: " + vehicleMemberDesc);
            }
            if (vehicleMember == null) return -1;
            object value = null;
            PropertyInfo prop = vehicleMember as PropertyInfo;
            FieldInfo field = vehicleMember as FieldInfo;
            if (prop != null) value = prop.GetValue(owner, null);
            else if (field != null) value = field.GetValue(owner);
            if (value == null) return 0;
            if (value is bool) return ((bool)value) ? 1 : 0;
            if (value is int) return ((int)value) > 0 ? 1 : 0;
            // Object reference (vehicle entity / attachment): being
            // attached to oneself does not count.
            if (object.ReferenceEquals(value, owner)) return 0;
            return 1;
        }
        catch (Exception ex)
        {
            desc = vehicleMemberDesc + " (probe error: " + ex.Message + ")";
            return -1;
        }
    }

    private static MemberInfo FindVehicleMember(Type type)
    {
        // Prefer an explicit boolean ("IsInVehicle" style), then an
        // object reference ("Vehicle" / "AttachedToEntity" style).
        string[] boolNames = new string[]
        {
            "IsInVehicle", "InVehicle", "isInVehicle", "IsRiding",
            "IsMounted", "isRiding"
        };
        string[] objectNames = new string[]
        {
            "Vehicle", "vehicle", "AttachedToEntity", "attachedToEntity",
            "AttachedEntity", "RidingEntity", "Mount"
        };
        BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                             BindingFlags.Instance;
        for (int i = 0; i < boolNames.Length; i++)
        {
            PropertyInfo p = type.GetProperty(boolNames[i], flags);
            if (p != null && p.PropertyType == typeof(bool) && p.CanRead) return p;
            FieldInfo f = type.GetField(boolNames[i], flags);
            if (f != null && f.FieldType == typeof(bool)) return f;
        }
        for (int i = 0; i < objectNames.Length; i++)
        {
            PropertyInfo p = type.GetProperty(objectNames[i], flags);
            if (p != null && p.CanRead && p.GetIndexParameters().Length == 0) return p;
            FieldInfo f = type.GetField(objectNames[i], flags);
            if (f != null) return f;
        }
        return null;
    }


    // ---- v1.4.0 crouch + jump-velocity probes (reflection) ----
    // No crouch/stealth or entity-velocity API is evidenced in our
    // sources. Probe by member name; inconclusive degrades to a
    // logged fallback in the caller, never a compile error.
    private static bool crouchProbeDone;
    private static MemberInfo crouchMember;
    private static string crouchMemberDesc = "not probed yet";

    public static int ProbeOwnerCrouching(EntityPlayer owner, out string desc)
    {
        desc = crouchMemberDesc;
        if (owner == null) return -1;
        try
        {
            if (!crouchProbeDone)
            {
                crouchProbeDone = true;
                string[] names = new string[]
                {
                    "IsCrouching", "Crouching", "isCrouching",
                    "IsSneaking", "Sneaking", "isSneaking",
                    "IsCrouched", "Crouched"
                };
                BindingFlags flags = BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.Instance;
                for (int i = 0; i < names.Length && crouchMember == null; i++)
                {
                    PropertyInfo prop = owner.GetType().GetProperty(names[i], flags);
                    if (prop != null && prop.PropertyType == typeof(bool) && prop.CanRead)
                        crouchMember = prop;
                    else
                    {
                        FieldInfo field = owner.GetType().GetField(names[i], flags);
                        if (field != null && field.FieldType == typeof(bool))
                            crouchMember = field;
                    }
                }
                crouchMemberDesc = (crouchMember != null)
                    ? owner.GetType().Name + "." + crouchMember.Name
                    : "no crouch/sneak bool member on " + owner.GetType().Name;
                desc = crouchMemberDesc;
                Log.Out("[K9] crouch probe member: " + crouchMemberDesc);
            }
            if (crouchMember == null) return -1;
            object value = null;
            PropertyInfo p2 = crouchMember as PropertyInfo;
            FieldInfo f2 = crouchMember as FieldInfo;
            if (p2 != null) value = p2.GetValue(owner, null);
            else if (f2 != null) value = f2.GetValue(owner);
            if (value is bool) return ((bool)value) ? 1 : 0;
            return -1;
        }
        catch (Exception ex)
        {
            desc = crouchMemberDesc + " (probe error: " + ex.Message + ")";
            return -1;
        }
    }

    private static bool jumpProbeDone;
    private static MemberInfo jumpMember;
    private static string jumpMemberDesc = "not probed yet";

    /// <summary>Try to give the entity a real jump velocity via a
    /// reflected Vector3 motion/velocity member. Returns false when
    /// no such writable member exists (caller uses the logged hop
    /// fallback). Never invents a compile-time API.</summary>
    public static bool TryApplyJumpVelocity(Entity entity, Vector3 velocity,
        out string desc)
    {
        desc = jumpMemberDesc;
        if (entity == null) return false;
        try
        {
            if (!jumpProbeDone)
            {
                jumpProbeDone = true;
                string[] names = new string[]
                {
                    "motion", "Motion", "velocity", "Velocity"
                };
                BindingFlags flags = BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.Instance;
                for (int i = 0; i < names.Length && jumpMember == null; i++)
                {
                    PropertyInfo prop = entity.GetType().GetProperty(names[i], flags);
                    if (prop != null && prop.PropertyType == typeof(Vector3) &&
                        prop.CanRead && prop.CanWrite)
                        jumpMember = prop;
                    else
                    {
                        FieldInfo field = entity.GetType().GetField(names[i], flags);
                        if (field != null && field.FieldType == typeof(Vector3))
                            jumpMember = field;
                    }
                }
                jumpMemberDesc = (jumpMember != null)
                    ? entity.GetType().Name + "." + jumpMember.Name
                    : "no writable Vector3 motion/velocity member on " +
                      entity.GetType().Name;
                desc = jumpMemberDesc;
                Log.Out("[K9] jump velocity probe member: " + jumpMemberDesc);
            }
            if (jumpMember == null) return false;
            PropertyInfo p2 = jumpMember as PropertyInfo;
            FieldInfo f2 = jumpMember as FieldInfo;
            Vector3 current = Vector3.zero;
            if (p2 != null)
            {
                object v = p2.GetValue(entity, null);
                if (v is Vector3) current = (Vector3)v;
                current.x = velocity.x;
                current.z = velocity.z;
                current.y = velocity.y;
                p2.SetValue(entity, current, null);
            }
            else if (f2 != null)
            {
                object v = f2.GetValue(entity);
                if (v is Vector3) current = (Vector3)v;
                current.x = velocity.x;
                current.z = velocity.z;
                current.y = velocity.y;
                f2.SetValue(entity, current);
            }
            return true;
        }
        catch (Exception ex)
        {
            desc = jumpMemberDesc + " (probe error: " + ex.Message + ")";
            return false;
        }
    }

    public static EntityK9Shepherd SpawnDogFor(EntityPlayer player)
    {
        World world = player.world;
        int classId = ResolveDogClassId();
        if (classId == -1)
        {
            Log.Warning("[K9] Entity class not found: searched '" +
                        DogEntityClassName + "' via EntityClass.GetId (returned -1) " +
                        "and registry scan; " + DescribeEntityRegistry());
            return null;
        }
        Log.Out("[K9] Summoning " + DogEntityClassName + " classId=" + classId);
        Vector3 look = player.GetLookVector();
        look.y = 0f;
        if (look.sqrMagnitude < 0.01f) look = Vector3.forward;
        look.Normalize();
        // Spawn side-behind the owner, never in front: v1.0.1 spawned
        // the dog 2.5m ahead, auto turrets opened fire on it and the
        // owner stood in the line of fire ("killed by <self>" 2s after
        // summoning, twice in the field log).
        Vector3 side = new Vector3(look.z, 0f, -look.x);
        Vector3 pos = player.position - look * 1.5f + side * 1.5f + Vector3.up * 0.25f;
        Vector3 rot = new Vector3(0f, player.rotation.y + 180f, 0f);
        Entity entity = EntityFactory.CreateEntity(classId, pos, rot);
        EntityK9Shepherd dog = entity as EntityK9Shepherd;
        if (dog == null)
        {
            Log.Warning("[K9] Spawned entity is not EntityK9Shepherd - check entityclasses Class property and that the DLL compiled.");
            return null;
        }
        dog.SetPosition(pos);
        dog.SetSpawnerSource(EnumSpawnerSource.StaticSpawner);
        world.SpawnEntityInWorld(dog);
        dog.BindOwner(player);
        return dog;
    }
}
