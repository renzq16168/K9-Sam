using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// v1.4.0 hotkey command layer (idea borrowed from other dog mods'
/// public feature lists; implementation is our own):
///   Home   come here (run to owner, drops current fight)
///   PgUp   follow
///   PgDn   stay / guard this spot
///   H      whistle recall + follow
///   End    make way (stop fighting, move behind the owner)
///   G      attack the zombie / hostile animal under the crosshair
///
/// Polling: a tiny MonoBehaviour created at mod init (DontDestroyOnLoad)
/// polls UnityEngine.Input each frame. EntityK9Shepherd.OnUpdateLive
/// also calls Ensure()+Poll() as a fallback in case the behaviour was
/// destroyed by a scene change; Poll() de-duplicates by frame number
/// so the two paths never double-fire.
///
/// Typing guard: keys are ignored while the cursor is visible
/// (menus / console / chat show a cursor in this game) or the app
/// has no focus. There is no public "chat is typing" API we have
/// evidence for, so cursor visibility is the probe; `k9 diag`
/// prints cursorVisible/lockState so a field report can confirm it.
/// Letter keys H/G therefore should not fire while typing, as long
/// as the chat/console UI shows the cursor (expected, unproven).
///
/// Server authority: commands mutate the server-side dog, same as
/// the whistle item action. On a pure client (dedicated server)
/// the hotkey only explains that instead of silently doing nothing.
/// </summary>
public class K9Hotkeys : MonoBehaviour
{
    private static string storedDogName;
    private static K9Hotkeys instance;
    private static int lastPollFrame = -1;
    private static float lastNoticeTime = -100f;
    private static float lastCommandTime = -100f;

    public static void Ensure()
    {
        if (instance != null) return;
        try
        {
            GameObject go = new GameObject("K9Hotkeys");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<K9Hotkeys>();
            Log.Out("[K9] hotkeys ready: Home=come PgUp=follow PgDn=stay H=whistle End=make-way G=attack-crosshair");
        }
        catch (Exception ex)
        {
            Log.Warning("[K9] hotkey component create failed: " + ex.Message +
                        " - falling back to polling from the dog update loop.");
        }
    }

    private void Update()
    {
        Poll();
    }

    public static string DescribeState()
    {
        string cam = "none";
        try { cam = (Camera.main != null) ? Camera.main.name : "none"; }
        catch (Exception) { }
        return "hotkeyComponent=" + (instance != null) +
               " cursorVisible=" + Cursor.visible +
               " lockState=" + Cursor.lockState +
               " focused=" + Application.isFocused +
               " cameraMain=" + cam;
    }

    public static void Poll()
    {
        if (Time.frameCount == lastPollFrame) return;
        lastPollFrame = Time.frameCount;
        try
        {
            if (!Application.isFocused) return;
            // Cursor visible = menu / console / chat / inventory.
            // Never steal keys from typing or UI navigation.
            if (Cursor.visible) return;

            string action = null;
            if (Input.GetKeyDown(KeyCode.Home)) action = "come";
            else if (Input.GetKeyDown(KeyCode.PageUp)) action = "follow";
            else if (Input.GetKeyDown(KeyCode.PageDown)) action = "stay";
            else if (Input.GetKeyDown(KeyCode.End)) action = "way";
            else if (Input.GetKeyDown(KeyCode.H)) action = "whistle";
            else if (Input.GetKeyDown(KeyCode.G)) action = "attack";
            else if (Input.GetKeyDown(KeyCode.V)) action = "store";
            else if (Input.GetKeyDown(KeyCode.B)) action = "stance";
            if (action == null) return;

            // Debounce: one command per 0.35s, so a key repeat or a
            // double poll path cannot stack orders.
            if (Time.time - lastCommandTime < 0.35f) return;
            lastCommandTime = Time.time;
            Execute(action);
        }
        catch (Exception ex)
        {
            Log.Warning("[K9] hotkey poll error: " + ex.Message);
        }
    }

    private static void NoticeThrottled(EntityPlayer player, string message)
    {
        if (Time.time - lastNoticeTime < 5f)
        {
            Log.Out("[K9] " + message);
            return;
        }
        lastNoticeTime = Time.time;
        K9Manager.Notify(player, message);
    }

    private static void Execute(string action)
    {
        World world = null;
        try { world = GameManager.Instance.World; } catch (Exception) { }
        if (world == null) return; // main menu: keys mean nothing
        EntityPlayer player = world.GetPrimaryPlayer();
        if (player == null || player.IsDead()) return;
        if (!(player is EntityPlayerLocal)) return;

        if (!SingletonMonoBehaviour<ConnectionManager>.Instance.IsServer)
        {
            NoticeThrottled(player, "联机客户端的热键指挥需要服务器端执行（服务器也要装 K9 MOD 并关 EAC）。");
            return;
        }

        string ownerId = K9Manager.GetPersistentId(player);
        EntityK9Shepherd dog = K9Manager.FindDogOf(world, ownerId, -1);
        if (action == "store")
        {
            // v1.9.0 free store/release like a drone (V key).
            if (dog != null)
            {
                storedDogName = dog.DogName;
                dog.MarkToUnload();
                K9Manager.Notify(player, storedDogName + " 已收回。按 V 随时放出来。");
                Log.Out("[K9] dog stored by owner (V).");
            }
            else
            {
                EntityK9Shepherd released = K9Manager.SpawnDogFor(player);
                if (released != null)
                {
                    if (!string.IsNullOrEmpty(storedDogName)) released.SetDogName(storedDogName);
                    K9Manager.Notify(player, released.DogName + " 放出来了，跟随作战。");
                    Log.Out("[K9] dog released by owner (V).");
                }
                else NoticeThrottled(player, "放出失败：看日志 [K9] 报错。");
            }
            return;
        }
        if (dog == null)
        {
            NoticeThrottled(player, "你还没有黑背。先用召唤券（按住左键）或放置犬舍召唤，热键指挥才生效。");
            return;
        }
        ExecuteForDog(action, player, dog);
    }

    /// <summary>Shared by hotkeys and the `k9` console verbs
    /// come/way/attack (console bypasses the cursor guard because
    /// the player typed the verb on purpose).</summary>
    public static void ExecuteForDog(string action, EntityPlayer player, EntityK9Shepherd dog)
    {
        if (action == "stance")
        {
            dog.Stance = (dog.Stance + 1) % 3;
            string[] names = new string[] { "协助（你打谁它打谁）", "防御（你被打它才反击）", "被动（只听手动指挥）" };
            K9Manager.Notify(player, dog.DogName + " 姿态：" + names[dog.Stance] + "（B 切换）");
        }
        else if (action == "come")
        {
            dog.StartComeHere(player);
            K9Manager.Notify(player, dog.DogName + "：过来！（Home；PgUp 跟随 / PgDn 待命 / H 口哨 / End 让路 / G 准星攻击）");
        }
        else if (action == "follow")
        {
            dog.SetMode(EntityK9Shepherd.ModeFollow);
            K9Manager.Notify(player, dog.DogName + "：跟随。（PgUp）");
        }
        else if (action == "stay")
        {
            dog.SetMode(EntityK9Shepherd.ModeGuard);
            K9Manager.Notify(player, dog.DogName + "：待命警戒。（PgDn，PgUp 或 H 叫它跟上）");
        }
        else if (action == "whistle")
        {
            try { player.PlayOneShot("wolfalert"); } catch (Exception) { }
            dog.StartComeHere(player);
            K9Manager.Notify(player, dog.DogName + " 听到口哨，跑回你身边跟随。（H）");
        }
        else if (action == "way")
        {
            dog.MakeWay(player);
            K9Manager.Notify(player, dog.DogName + "：让路，退到你身后。（End）");
        }
        else if (action == "attack")
        {
            CommandAttackCrosshair(player, dog);
        }
    }

    /// <summary>
    /// G key: attack whatever hostile creature is under the
    /// crosshair. Target finding, in order:
    /// 1. Physics raycast from Camera.main (true crosshair, walls
    ///    block the order). Owner/dog colliders are skipped.
    /// 2. If physics hits nothing at all (entity colliders may sit
    ///    on a layer the ray misses), a geometric cone search along
    ///    the owner's look vector over world.Entities. This ignores
    ///    block occlusion, so the cone is kept tight and the method
    ///    used is logged for field diagnosis.
    /// Players / traders / peaceful animals are refused with a
    /// message; only zombies and wild hostile animals are accepted.
    /// </summary>
    public static void CommandAttackCrosshair(EntityPlayer player, EntityK9Shepherd dog)
    {
        string method = "";
        bool blocked = false;
        EntityAlive target = FindCrosshairTarget(player, dog, out method, out blocked);
        if (target == null)
        {
            K9Manager.Notify(player, blocked
                ? dog.DogName + "：准星被挡住了，指不到目标。换个角度再按 G。"
                : dog.DogName + "：准星没有指向僵尸或敌对动物。瞄准它再按 G。");
            Log.Out("[K9] crosshair attack: no target (method=" + method +
                    " blocked=" + blocked + ")");
            return;
        }

        string category = K9Manager.ClassifyTarget(target, dog);
        string label = target.GetType().Name + " id=" + target.entityId;
        if (category == "zombie" || category == "hostileAnimal")
        {
            dog.CommandAttack(target);
            K9Manager.Notify(player, dog.DogName + "：上！攻击准星指向的" +
                (category == "zombie" ? "僵尸" : "敌对动物") + "。（G）");
            Log.Out("[K9] crosshair attack ordered: " + label +
                    " category=" + category + " method=" + method +
                    " distFromOwner=" + target.GetDistance(player).ToString("0.0"));
        }
        else
        {
            string what = category == "player" ? "玩家"
                : category == "trader" ? "商人/NPC"
                : category == "dog" ? "它自己"
                : category == "peacefulAnimal" ? "和平动物"
                : "这个目标";
            K9Manager.Notify(player, dog.DogName + " 不会攻击" + what +
                "。G 只对僵尸和敌对动物下令。");
            Log.Out("[K9] crosshair attack REFUSED: " + label +
                    " category=" + category + " method=" + method);
        }
    }

    private static EntityAlive FindCrosshairTarget(EntityPlayer player,
        EntityK9Shepherd dog, out string method, out bool blocked)
    {
        method = "none";
        blocked = false;
        const float range = 60f;

        // 1) Physics raycast from the main camera.
        try
        {
            Camera cam = Camera.main;
            if (cam != null)
            {
                Ray ray = new Ray(cam.transform.position, cam.transform.forward);
                RaycastHit[] hits = Physics.RaycastAll(ray, range);
                if (hits != null && hits.Length > 0)
                {
                    Array.Sort(hits, delegate(RaycastHit a, RaycastHit b)
                    {
                        return a.distance.CompareTo(b.distance);
                    });
                    for (int i = 0; i < hits.Length; i++)
                    {
                        Collider col = hits[i].collider;
                        if (col == null) continue;
                        // Ignore very close hits: first-person arms /
                        // held-item colliders sit centimetres from the
                        // camera and must not block every order.
                        if (hits[i].distance < 0.6f) continue;
                        Entity ent = col.GetComponentInParent<Entity>();
                        if (ent == player || ent == dog) continue;
                        EntityAlive alive = ent as EntityAlive;
                        if (alive != null && alive.IsAlive())
                        {
                            method = "physics-camera";
                            return alive;
                        }
                        // First real obstruction is a block / prop /
                        // dead body: the crosshair is not on a living
                        // target, and the geometric fallback must not
                        // order an attack through the wall.
                        method = "physics-camera";
                        blocked = true;
                        Log.Out("[K9] crosshair ray blocked by " + col.name +
                                " at " + hits[i].distance.ToString("0.0") + "m");
                        return null;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning("[K9] crosshair physics ray failed, geometric fallback: " + ex.Message);
        }

        // 2) Geometric cone along the owner's look vector. Uses
        // entity world positions (same space the follow logic uses),
        // so it is immune to camera/origin offsets.
        try
        {
            World world = player.world;
            if (world == null || world.Entities == null || world.Entities.dict == null)
                return null;
            Vector3 origin = player.position + Vector3.up * 1.62f;
            Vector3 dir = player.GetLookVector();
            if (dir.sqrMagnitude < 0.01f) return null;
            dir.Normalize();
            EntityAlive best = null;
            float bestScore = float.MaxValue;
            foreach (KeyValuePair<int, Entity> pair in world.Entities.dict)
            {
                EntityAlive e = pair.Value as EntityAlive;
                if (e == null || !e.IsAlive() || e == player || e == dog) continue;
                Vector3 center = e.position + Vector3.up * 0.9f;
                Vector3 to = center - origin;
                float along = Vector3.Dot(to, dir);
                if (along < 1f || along > range) continue;
                Vector3 closest = origin + dir * along;
                float perp = Vector3.Distance(center, closest);
                float threshold = 0.85f + along * 0.018f;
                if (perp > threshold) continue;
                float score = perp / along; // angular error
                if (score < bestScore)
                {
                    bestScore = score;
                    best = e;
                }
            }
            if (best != null) method = "geometric-lookvector";
            return best;
        }
        catch (Exception ex)
        {
            Log.Warning("[K9] crosshair geometric search failed: " + ex.Message);
            return null;
        }
    }
}
