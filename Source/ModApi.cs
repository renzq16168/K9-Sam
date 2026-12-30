using System;
using System.Collections.Generic;

/// <summary>Entry point discovered by the game's ModAPI loader.</summary>
public class K9GermanShepherdModApi : IModApi
{
    public void InitMod(Mod _modInstance)
    {
        // v1.0.2: Harmony turret guard (owner + dog protection from
        // own auto turrets). Installed manually with reflection-found
        // targets; failure degrades to a log line, mod still loads.
        try { K9TurretGuard.Install(); }
        catch (Exception ex)
        {
            Log.Warning("[K9] turret guard install failed: " + ex.Message +
                        " - dog immunity still active, owner turret protection OFF.");
        }
        // v1.4.0 hotkey command layer (Home/PgUp/PgDn/H/End/G).
        // Failure degrades to polling from the dog update loop.
        try { K9Hotkeys.Ensure(); }
        catch (Exception ex)
        {
            Log.Warning("[K9] hotkey init failed: " + ex.Message +
                        " - dog-loop polling fallback still active.");
        }
        Log.Out("[K9] K9 German Shepherd v1.4.0 loaded. Hotkeys: Home=come PgUp=follow PgDn=stay H=whistle End=make-way G=attack-crosshair. Commands: k9 diag/follow/stay/guard/recall/come/way/attack/dismiss/name");
    }
}

/// <summary>
/// Console commands (F1):
///   k9 diag     - report dog/owner binding and resolved persistent id
///   k9 follow   - dog follows you
///   k9 stay     - dog stays and guards the spot
///   k9 guard    - same as stay in M2 (patrol arrives later)
///   k9 recall   - teleport dog to you and follow
///   k9 dismiss  - remove your dog (frees the 1-dog slot)
///   k9 name     - show your dog's name
///   k9 name 小黑 - rename your dog (any name, Chinese OK)
///   k9 come     - same as Home hotkey (run to you, drop fight)
///   k9 way      - same as End hotkey (make way behind you)
///   k9 attack   - same as G hotkey (attack crosshair target)
/// </summary>
public class ConsoleCmdK9 : ConsoleCmdAbstract
{
    public override bool IsExecuteOnClient
    {
        get { return true; }
    }

    public override string[] getCommands()
    {
        return new string[] { "k9" };
    }

    public override string getDescription()
    {
        return "K9 German Shepherd companion commands.";
    }

    public override string getHelp()
    {
        return "k9 diag|follow|stay|guard|recall|come|way|attack|dismiss|name [名字]  (hotkeys Home/PgUp/PgDn/H/End/G)";
    }

    public override void Execute(List<string> _params, CommandSenderInfo _senderInfo)
    {
        string verb = (_params != null && _params.Count > 0)
            ? _params[0].ToLowerInvariant() : "diag";

        World world = GameManager.Instance.World;
        if (world == null)
        {
            Log.Warning("[K9] No world loaded.");
            return;
        }

        EntityPlayer player = world.GetPrimaryPlayer();
        if (player == null)
        {
            Log.Warning("[K9] No primary player (dedicated server console?). Run in game.");
            return;
        }

        string ownerId = K9Manager.GetPersistentId(player);
        EntityK9Shepherd dog = K9Manager.FindDogOf(world, ownerId, -1);

        if (verb == "diag")
        {
            Log.Out("[K9] diag: player=" + player.EntityName +
                    " entityId=" + player.entityId +
                    " persistentId=" + ownerId);
            Log.Out("[K9] diag: " + K9Manager.DescribeEntityRegistry() +
                    ", ResolveDogClassId=" + K9Manager.ResolveDogClassId() +
                    " (negative id is normal; -1 means not registered)");
            List<EntityK9Shepherd> dogs = K9Manager.GetAllDogs(world);
            Log.Out("[K9] diag: dogs in world=" + dogs.Count);
            for (int i = 0; i < dogs.Count; i++)
            {
                Log.Out("[K9] diag: dog entityId=" + dogs[i].entityId +
                        " name=" + dogs[i].DogName +
                        " entityName=" + dogs[i].EntityName +
                        " owner=" + dogs[i].OwnerPersistentId +
                        " mode=" + dogs[i].Mode +
                        " hp=" + dogs[i].Health);
            }
            Log.Out("[K9] diag: appearance " + K9Appearance.LastReport);
            Log.Out("[K9] diag: " + K9Hotkeys.DescribeState());
            string vehicleDesc;
            int vehicleState = K9Manager.ProbeOwnerVehicle(player, out vehicleDesc);
            string crouchDesc;
            int crouchState = K9Manager.ProbeOwnerCrouching(player, out crouchDesc);
            Log.Out("[K9] diag: crouch probe=" + crouchState +
                    " (1=crouching, 0=not, -1=inconclusive) member=" + crouchDesc);
            Log.Out("[K9] diag: vehicle probe=" + vehicleState +
                    " (1=in vehicle, 0=not, -1=inconclusive) member=" + vehicleDesc);
            if (dog == null)
                Log.Out("[K9] diag: you have no bonded dog yet.");
            return;
        }

        if (dog == null)
        {
            K9Manager.Notify(player, "你还没有黑背。先用召唤券（按住左键）或放置犬舍召唤。");
            return;
        }

        if (verb == "follow")
        {
            dog.SetMode(EntityK9Shepherd.ModeFollow);
            K9Manager.Notify(player, dog.DogName + "：跟随。");
        }
        else if (verb == "stay" || verb == "guard")
        {
            dog.SetMode(verb == "guard"
                ? EntityK9Shepherd.ModeGuard : EntityK9Shepherd.ModeStay);
            K9Manager.Notify(player, dog.DogName + "：待命看家。");
        }
        else if (verb == "recall")
        {
            dog.SetMode(EntityK9Shepherd.ModeFollow);
            dog.TeleportBehindOwner(player);
            K9Manager.Notify(player, dog.DogName + " 回到你身边了。");
        }
        else if (verb == "name")
        {
            if (_params.Count < 2)
            {
                K9Manager.Notify(player, "你的狗叫「" + dog.DogName +
                    "」。起名/改名：k9 name 小黑（任意名字，中文也行）");
            }
            else
            {
                string wanted = string.Join(" ",
                    _params.GetRange(1, _params.Count - 1).ToArray());
                string old = dog.DogName;
                string now = dog.SetDogName(wanted);
                K9Manager.Notify(player, "它现在叫「" + now + "」了" +
                    (old != now ? "（原名「" + old + "」）" : "") +
                    "。名字在它头顶显示，存档重进还在。");
            }
        }
        else if (verb == "come" || verb == "way" || verb == "attack")
        {
            K9Hotkeys.ExecuteForDog(verb, player, dog);
        }
        else if (verb == "dismiss")
        {
            dog.MarkToUnload();
            K9Manager.Notify(player, dog.DogName + " 已送走，可以重新部署。");
        }
        else
        {
            Log.Out("[K9] " + getHelp());
        }
    }
}
