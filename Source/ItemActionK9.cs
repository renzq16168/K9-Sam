using System;
using UnityEngine;

/// <summary>
/// Ticket / whistle item action.
///
/// XML: &lt;property name="Class" value="K9Summon, K9GermanShepherd"/&gt;
/// (vanilla SpawnEntity -> ItemActionSpawnEntity; mod classes are
/// referenced as "Name, Assembly" like SCore's "&lt;className&gt;, SCore").
/// Item property K9Action selects behaviour: "summon" (adoption ticket)
/// or "whistle" (toggle follow/stay, recall on right click slot).
///
/// v1.0.2: derive from plain ItemAction, NOT ItemActionSpawnEntity.
/// Field log showed every ticket summon produced TWO dogs: our bonded
/// one plus an unowned vanilla-spawned one (base class Spawn() using
/// the XML Entity property) that then tried to adopt and got removed.
/// Plain ItemAction has no vanilla spawn; ExecuteAction below is the
/// only spawn path (server-side, bonded, limit-checked, consumes).
/// </summary>
public class ItemActionK9Summon : ItemAction
{
    public override void ExecuteAction(ItemActionData _actionData, bool _bReleased)
    {
        if (!_bReleased) return;
        if (_actionData == null || _actionData.invData == null) return;

        EntityPlayer player = _actionData.invData.holdingEntity as EntityPlayer;
        if (player == null) return;

        string mode = "summon";
        try
        {
            ItemValue held = _actionData.invData.itemValue;
            if (held != null && held.ItemClass != null &&
                held.ItemClass.Properties.Values.ContainsKey("K9Action"))
                mode = held.ItemClass.Properties.Values["K9Action"];
        }
        catch (Exception) { }

        if (!SingletonMonoBehaviour<ConnectionManager>.Instance.IsServer)
        {
            // Dedicated-server clients: the action runs server-side when
            // the use is replicated; nothing safe to do locally in M2.
            // Single player / host is always server.
            K9Manager.Notify(player, "联机客户端请让服务器也装 K9 MOD（M2 需全员安装并关 EAC）。");
            return;
        }

        if (mode == "whistle")
            UseWhistle(player);
        else
            UseTicket(player);
    }

    private static float lastSummonTime = -100f;

    private void UseTicket(EntityPlayer player)
    {
        // Debounce: Action0+Action1 both carry this action; a held
        // button must not double-summon.
        if (Time.time - lastSummonTime < 3f) return;
        lastSummonTime = Time.time;
        string ownerId = K9Manager.GetPersistentId(player);
        EntityK9Shepherd existing = K9Manager.FindDogOf(player.world, ownerId, -1);
        if (existing != null)
        {
            existing.TeleportBehindOwner(player); K9Manager.Notify(player, existing.DogName + " 回到你身边了。");
            return;
        }
        EntityK9Shepherd dog = K9Manager.SpawnDogFor(player);
        if (dog == null)
        {
            K9Manager.Notify(player, "召唤失败：看控制台日志 [K9] 开头的报错。");
            return;
        }
        // Consume one ticket.
        try { player.inventory.DecHoldingItem(1); }
        catch (Exception) { }
        try { player.Buffs.AddBuff("buffK9OwnerBond"); }
        catch (Exception) { }
        K9Manager.Notify(player, dog.DogName + " 已与你绑定，战斗伙伴就位。起名：控制台 k9 name 小黑。热键：Home 过来 / PgUp 跟随 / PgDn 待命 / H 口哨 / End 让路 / G 攻击准星僵尸。它只咬僵尸、发现僵尸会吠叫预警，炮台和陷阱伤不到它。");
    }

    private void UseWhistle(EntityPlayer player)
    {
        string ownerId = K9Manager.GetPersistentId(player);
        EntityK9Shepherd dog = K9Manager.FindDogOf(player.world, ownerId, -1);
        if (dog == null)
        {
            K9Manager.Notify(player, "你还没有黑背。先用召唤券或犬舍召唤。");
            return;
        }
        // Single-argument PlayOneShot(string) is the form confirmed in
        // vanilla ItemActionEat (per a public V3.2 modlet's decompile
        // notes); the 2-arg form pulled in UnityEngine.AnimationEvent.
        try { player.PlayOneShot("wolfalert"); }
        catch (Exception) { }

        if (dog.Mode == EntityK9Shepherd.ModeFollow)
        {
            dog.SetMode(EntityK9Shepherd.ModeStay);
            K9Manager.Notify(player, dog.DogName + "：待命（原地警戒，僵尸靠近会咬）。");
        }
        else
        {
            // v1.1.0: recall means RUN to the owner like a real dog.
            // Teleport only happens via the normal follow leash
            // (>40m or stuck), not at whistle range.
            dog.StartRecall();
            K9Manager.Notify(player, dog.DogName + " 听到口哨，跑回你身边了。");
        }
    }
}
