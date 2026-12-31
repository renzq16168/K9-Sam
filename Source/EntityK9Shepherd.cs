using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// K9 German Shepherd entity (M2 core).
///
/// Design notes (all APIs checked against SCore 3.5 source, which targets
/// game V3.5.0 b16, and the V3.4 raw entityclasses):
/// - Base class stays EntityEnemyAnimal (the wolf class) so the wolf
///   prefab, animations, sounds and hand item keep working. The XML
///   AITarget class lists already restrict it to hunting EntityZombie.
/// - Follow/stay logic runs from OnUpdateLive (throttled) instead of a
///   custom EAI task, because the XML AITask name -> class mapping for
///   mod assemblies is not publicly documented. moveHelper.SetMoveTo is
///   the same call SCore's follow/guard tasks use.
/// - Turret/trap protection lives in DamageEntity: junk turrets are
///   EntityTurret, block traps and powered turrets report no attacker
///   entity (or the turret owner), so those sources are ignored. Zombie
///   and wild-animal damage still applies normally.
/// - Owner binding + mode persist via Write/Read (PooledBinaryWriter /
///   PooledBinaryReader, the V3.3+ signatures SCore uses) and are mirrored
///   into Buffs custom vars for cheap checks elsewhere.
/// </summary>
public class EntityK9Shepherd : EntityEnemyAnimal
{
    public const int ModeFollow = 0;
    public const int ModeStay = 1;
    public const int ModeGuard = 2;

    private const int SaveMagic = 0x4B3902; // "K9" + format 2
    private const float FollowStopDistance = 2.5f;
    private const float FollowStartDistance = 3.5f;
    private const float TeleportDistance = 40f;
    private const float AdoptDistance = 8f;
    private const float CombatLeashDistance = 30f;

    public string OwnerPersistentId = "";
    public int OwnerEntityId = -1;
    public int Mode = ModeFollow;
    public int Stance; // 0 Assist, 1 Defensive, 2 Passive (WoW hunter pet)
    public string DogName = "Sam";
    public Vector3 GuardPosition = Vector3.zero;

    private int tickCounter;
    private Vector3 lastStuckCheckPos = Vector3.zero;
    private float stuckSeconds;
    private float lastOwnerDist = -1f;
    private float noProgressSeconds;
    private bool adoptChecked;

    // v1.1.0 behaviour state
    private bool appearanceApplied;
    private float nextAppearanceTryTime;
    private float lastTickTime = -1f;
    private Vector3 lastOwnerPos = Vector3.zero;
    private bool hasLastOwnerPos;
    private float ownerSpeed;
    private float ownerStillSeconds;
    private Vector3 smoothedDest = Vector3.zero;
    private bool hasSmoothedDest;
    private int idleState; // 0 settle, 1 sniff-wander, 2 return
    private Vector3 idleDest = Vector3.zero;
    private float idleUntil;
    private float nextIdleActionTime;
    private float recallUntil = -1f;
    private float nextPounceTime;
    private float retreatUntil = -1f;
    private float nextRetreatTime;
    private int lastOwnerHealth = -1;
    private int collisionIgnoredForEntityId = -1;
    private System.Random rng;
    private bool sitPoseAttached;
    private bool nameplateAttached;
    private float settleStartTime = -1f;

    // v1.3.0 smoothness state. Root causes of the choppy motion:
    // logic ticked only ~2x/sec, every tick re-issued SetMoveTo
    // (path reset + turn snap), commanded speed jumped instantly
    // between pace bands, and destination smoothing was per-tick
    // instead of per-second. Fixes below: tick ~5x/sec, cache the
    // last issued move and only re-issue on real change, smooth
    // the commanded speed with accel/decel limits, brake when
    // arriving, and smooth the destination with a time constant.
    // v1.4.0 command state (hotkeys Home/PgUp/PgDn/H/End/G).
    // suppressCombatUntil: after come/make-way the dog must not
    // instantly re-acquire a fight (protect-owner included) or the
    // order looks ignored. wayUntil: make-way override movement
    // behind the owner, any mode. commandedTarget: G-key order,
    // bypasses the normal 30m combat leash up to a hard cap.
    private float suppressCombatUntil = -1f;
    private float wayUntil = -1f;
    private float waySideSign = 1f;
    private float nextAutoWayTime = -1f;
    private float blockedSeconds;
    private EntityAlive commandedTarget;
    private float commandedUntil = -1f;
    private bool ownerWasInVehicle;
    private bool vehicleFallbackLogged;
    // v1.4.0 alert/bark + crouch + jump state
    private float nextBarkTime;
    private int pendingBarks;
    private string pendingBarkSound = "wolfalert";
    private float pendingBarkInterval = 0.45f;
    private float lastAlertBarkTime = -100f;
    private int lastAlertBarkLevel;
    private bool crouchFallbackLogged;
    private float nextHopTime;
    private bool hopMethodLogged;

    private float currentFrac;          // smoothed commanded speed fraction
    private Vector3 lastIssuedDest = Vector3.zero;
    private float lastIssuedFrac = -1f;
    private float lastIssuedTime = -10f;
    private bool moveIssued;            // a SetMoveTo is currently active
    private float pounceStartTime = -1f;

    /// <summary>Actual ground speed (m/s, smoothed), measured in
    /// TickLogic. K9SitPose uses it to scale gait playback so feet
    /// match ground speed (less foot-sliding).</summary>
    public float ActualSpeed { get; private set; }
    private Vector3 lastSelfPos = Vector3.zero;
    private bool hasLastSelfPos;

    /// <summary>0 = stand, 1 = sit. Driven by TickLogic, consumed
    /// every frame by K9SitPose (procedural sit at owner's feet).</summary>
    public float SitTarget { get; private set; }

    /// <summary>v1.4.0 low/alert posture 0..1 (stealth follow when
    /// the owner crouches, guard alert when a zombie is near).
    /// Consumed by K9SitPose procedural crouch.</summary>
    public float CrouchTarget { get; private set; }

    /// <summary>v1.4.0 bark-alert level 0 none, 1 low growl
    /// (zombie in the area), 2 bark (close / targeting owner),
    /// 3 frenzied (owner hurt / zombie on owner / pack close).
    /// Pose component raises ears/head toward AlertPosition.</summary>
    public int AlertLevel { get; private set; }
    public Vector3 AlertPosition { get; private set; }

    /// <summary>Time.time of the last obstacle-jump pulse; pose
    /// component plays the jump arc / animator jump trigger.</summary>
    public float JumpPulseTime { get; private set; }

    public bool HasOwner
    {
        get { return !string.IsNullOrEmpty(OwnerPersistentId); }
    }

    public EntityPlayer GetOwner()
    {
        if (world == null) return null;
        if (OwnerEntityId > 0)
        {
            EntityPlayer byId = world.GetEntity(OwnerEntityId) as EntityPlayer;
            if (byId != null && K9Manager.GetPersistentId(byId) == OwnerPersistentId)
                return byId;
        }
        // Owner may have reconnected with a new entity id: match by
        // persistent id among online players.
        List<EntityPlayer> players = K9Manager.GetOnlinePlayers(world);
        for (int i = 0; i < players.Count; i++)
        {
            if (K9Manager.GetPersistentId(players[i]) == OwnerPersistentId)
            {
                OwnerEntityId = players[i].entityId;
                return players[i];
            }
        }
        return null;
    }

    public void BindOwner(EntityPlayer player)
    {
        OwnerPersistentId = K9Manager.GetPersistentId(player);
        OwnerEntityId = player.entityId;
        Mode = ModeFollow;
        adoptChecked = true;
        SyncCustomVars();
        SetEntityName(DogName);
        Log.Out("[K9] " + DogName + " (entity " + entityId + ") bonded to " + player.EntityName);
    }

    public const string DefaultDogName = "Sam";
    public const int MaxDogNameLength = 16;

    /// <summary>v1.2.0 naming: any name the player types (Chinese
    /// included), trimmed and length-capped. Empty resets to the
    /// default. SetEntityName keeps the game's own entity name in
    /// sync; the visible overhead label is K9Nameplate. The name
    /// persists in Write/Read with the owner binding.</summary>
    public string SetDogName(string newName)
    {
        string name = (newName ?? "").Trim();
        if (name.Length > MaxDogNameLength)
            name = name.Substring(0, MaxDogNameLength);
        if (name.Length == 0) name = DefaultDogName;
        DogName = name;
        try { SetEntityName(DogName); } catch (Exception) { }
        Log.Out("[K9] dog renamed to " + DogName + " (entity " + entityId + ")");
        return DogName;
    }

    public void SetMode(int mode)
    {
        Mode = mode;
        if (mode == ModeGuard || mode == ModeStay)
            GuardPosition = position;
        idleState = 0;
        recallUntil = -1f;
        wayUntil = -1f;
        blockedSeconds = 0f;
        hasSmoothedDest = false;
        SyncCustomVars();
    }

    /// <summary>Whistle recall: run to the owner (teleport only if
    /// beyond the normal 40m follow leash or stuck, as before).</summary>
    public void StartRecall()
    {
        Mode = ModeFollow;
        idleState = 0;
        recallUntil = Time.time + 30f;
        hasSmoothedDest = false;
        SyncCustomVars();
    }

    /// <summary>v1.4.0 Home / H: come here NOW. Unlike the whistle
    /// item (which lets a nearby fight finish), an explicit come
    /// order drops the current fight and suppresses re-acquiring
    /// one for a few seconds, then runs to the owner (teleport only
    /// via the normal &gt;40m follow leash).</summary>
    public void StartComeHere(EntityPlayer owner)
    {
        commandedTarget = null;
        commandedUntil = -1f;
        wayUntil = -1f;
        try { SetAttackTarget(null, 0); } catch (Exception) { }
        suppressCombatUntil = Time.time + 5f;
        StartRecall();
        Log.Out("[K9] " + DogName + " come-here order (dist=" +
                (owner != null ? GetDistance(owner).ToString("0.0") : "?") + ")");
    }

    /// <summary>v1.4.0 End / k9 way: stop fighting and move behind
    /// the owner (~2.2m back, offset to the side the dog is already
    /// on so it does not cross through the owner). Clears a blocked
    /// doorway. In stay/guard mode the spot behind the owner becomes
    /// the new guard spot, so it does not walk back into the door.</summary>
    public void MakeWay(EntityPlayer owner)
    {
        commandedTarget = null;
        commandedUntil = -1f;
        try { SetAttackTarget(null, 0); } catch (Exception) { }
        suppressCombatUntil = Time.time + 3.5f;
        recallUntil = -1f;
        idleState = 0;
        hasSmoothedDest = false;
        if (owner != null)
        {
            Vector3 look = FlatLook(owner);
            Vector3 side = new Vector3(look.z, 0f, -look.x);
            Vector3 toDog = position - owner.position;
            toDog.y = 0f;
            waySideSign = Vector3.Dot(toDog, side) >= 0f ? 1f : -1f;
            if (Mode == ModeStay || Mode == ModeGuard)
                GuardPosition = owner.position - look * 2.2f +
                                side * (0.9f * waySideSign);
        }
        wayUntil = Time.time + 6f;
        Log.Out("[K9] " + DogName + " make-way order");
    }

    /// <summary>v1.4.0 G: attack this specific hostile creature.
    /// Caller (K9Hotkeys) already refused players/traders/peaceful
    /// animals. The order lasts 45s or until the target dies, and
    /// bypasses the 30m combat leash (hard cap 55m from owner in
    /// TickLogic). Zombie biting uses the existing XML EAI as
    /// before; a hostile-animal target is chased manually because
    /// the XML approach task is class-filtered to EntityZombie, so
    /// whether the bite itself lands on an animal is a field-test
    /// point (logged below).</summary>
    public void CommandAttack(EntityAlive target)
    {
        if (target == null) return;
        commandedTarget = target;
        commandedUntil = Time.time + 45f;
        suppressCombatUntil = -1f;
        wayUntil = -1f;
        recallUntil = -1f;
        idleState = 0;
        try { SetAttackTarget(target, 0); } catch (Exception) { }
        Log.Out("[K9] " + DogName + " commanded attack: " +
                target.GetType().Name + " id=" + target.entityId);
    }

    private float Rand(float min, float max)
    {
        if (rng == null) rng = new System.Random(entityId * 7919 + 104729);
        return min + (float)rng.NextDouble() * (max - min);
    }

    private float AggroSpeed()
    {
        try
        {
            float s = GetMoveSpeedAggro();
            if (s > 0.05f) return s;
        }
        catch (Exception) { }
        return 1.2f;
    }

    private float tickDt = 0.2f;

    /// <summary>v1.3.0: single entry point for movement orders.
    /// Smooths the commanded speed (accel/decel limits, so starts
    /// and stops don't jerk) and caches the last order: SetMoveTo
    /// is only re-issued when the destination moved, the speed
    /// changed, or a second passed. Re-issuing every tick reset
    /// the path and snapped the heading.</summary>
    private void IssueMove(Vector3 dest, float targetFrac, bool urgent)
    {
        float rate = urgent ? 3.2f : (targetFrac > currentFrac ? 1.5f : 2.4f);
        currentFrac = Mathf.MoveTowards(currentFrac, targetFrac, rate * tickDt);
        float now = Time.time;
        bool destChanged = Vector3.Distance(dest, lastIssuedDest) > 0.35f;
        bool fracChanged = Mathf.Abs(currentFrac - lastIssuedFrac) > 0.07f;
        if (moveIssued && !destChanged && !fracChanged && now - lastIssuedTime < 1f)
            return;
        moveHelper.SetMoveTo(dest, false, AggroSpeed() * currentFrac);
        lastIssuedDest = dest;
        lastIssuedFrac = currentFrac;
        lastIssuedTime = now;
        moveIssued = true;
    }

    /// <summary>Stop once, not every tick (repeated Stop() calls
    /// also reset movement state). Speed eases back to zero so the
    /// next start ramps up instead of lunging.</summary>
    private void IssueStop()
    {
        currentFrac = Mathf.MoveTowards(currentFrac, 0f, 2.4f * tickDt);
        if (!moveIssued) return;
        moveHelper.Stop();
        moveIssued = false;
        lastIssuedFrac = -1f;
    }

    private void SyncCustomVars()
    {
        try
        {
            Buffs.SetCustomVar("k9OwnerEntityId", OwnerEntityId);
            Buffs.SetCustomVar("k9Mode", Mode);
        }
        catch (Exception) { }
    }

    public override bool IsSavedToFile()
    {
        // A bonded dog must survive chunk unload / save reload even if it
        // was spawned dynamically (ticket / kennel / console).
        if (HasOwner) return true;
        return base.IsSavedToFile();
    }

    public override void OnUpdateLive()
    {
        base.OnUpdateLive();

        // v1.1.0 appearance: visual only, must run on clients too
        // (remote copies included), so before the server gate below.
        // Model may load a moment after spawn: retry every 2s.
        if (!appearanceApplied && Time.time >= nextAppearanceTryTime)
        {
            nextAppearanceTryTime = Time.time + 2f;
            try { appearanceApplied = K9Appearance.TryApply(this); }
            catch (Exception ex)
            {
                Log.Warning("[K9] appearance error: " + ex.Message);
                appearanceApplied = true; // don't spam; vanilla look stays
            }
        }

        if (!nameplateAttached)
        {
            nameplateAttached = true;
            try
            {
                K9Nameplate plate = gameObject.AddComponent<K9Nameplate>();
                plate.Dog = this;
            }
            catch (Exception ex)
            {
                Log.Warning("[K9] nameplate attach failed: " + ex.Message);
            }
        }

        if (!sitPoseAttached)
        {
            sitPoseAttached = true;
            try
            {
                K9SitPose pose = gameObject.AddComponent<K9SitPose>();
                pose.Dog = this;
            }
            catch (Exception ex)
            {
                Log.Warning("[K9] sit pose attach failed: " + ex.Message);
            }
        }

        // v1.4.0 hotkeys: poll here too (frame-de-duplicated in
        // K9Hotkeys) so commands still work if the standalone
        // hotkey component was destroyed by a scene change. Runs
        // before the server gate; K9Hotkeys itself checks that the
        // local player exists, cursor is hidden (not typing), and
        // this peer is the server before touching the dog.
        K9Hotkeys.Ensure();
        K9Hotkeys.Poll();

        // Server authoritative: remote copies just render.
        if (isEntityRemote) return;
        if (!SingletonMonoBehaviour<ConnectionManager>.Instance.IsServer) return;
        if (IsDead()) return;

        tickCounter++;
        if (tickCounter % 4 != 0) return; // v1.3.0: ~5 checks/sec at 20 tps (was 2)

        try
        {
            TickLogic();
        }
        catch (Exception ex)
        {
            Log.Warning("[K9] TickLogic error: " + ex.Message);
        }
    }

    private void TickLogic()
    {
        float now = Time.time;
        float dt = (lastTickTime > 0f) ? Mathf.Clamp(now - lastTickTime, 0.05f, 2f) : 0.2f;
        lastTickTime = now;
        tickDt = dt;
        // Measure real ground speed for gait matching (v1.3.0).
        if (hasLastSelfPos)
        {
            Vector3 delta = position - lastSelfPos;
            delta.y = 0f;
            float inst = delta.magnitude / dt;
            ActualSpeed = ActualSpeed * 0.65f + inst * 0.35f;
        }
        lastSelfPos = position;
        hasLastSelfPos = true;
        SitTarget = 0f; // re-decided below; combat/move/recall = stand
        CrouchTarget = 0f; // re-decided below (stealth/guard alert)
        ProcessPendingBarks(now);

        if (!HasOwner)
        {
            TryAdoptNearestPlayer();
            return;
        }

        EntityPlayer owner = GetOwner();
        if (owner == null || owner.IsDead())
        {
            // Owner offline/dead: hold position, keep fighting zombies
            // that come to us (XML AITarget still runs).
            IssueStop();
            hasLastOwnerPos = false;
            return;
        }

        IgnoreCollisionWithOwner(owner);
        TrackOwnerMotion(owner, dt);

        // v1.4.0 vehicle safety. Reflection probe first: while the
        // owner is in a vehicle the dog waits instead of chasing the
        // car / teleporting into the road every 40m; when the owner
        // gets out it runs back (StartRecall). If the probe is
        // inconclusive (-1) we say so once in the log and the follow
        // section below uses owner speed as a fallback signal.
        string vehicleDesc;
        int vehicleState = K9Manager.ProbeOwnerVehicle(owner, out vehicleDesc);
        if (vehicleState == 1)
        {
            if (!ownerWasInVehicle)
            {
                ownerWasInVehicle = true;
                Log.Out("[K9] " + DogName + " owner in vehicle (" + vehicleDesc +
                        "), waiting instead of chasing.");
                K9Manager.Notify(owner, DogName + " 跟上车了，像无人机一样传送跟随。");
            }
            // v1.8.0 drone-style: teleport-follow the vehicle so the
            // dog explores with you instead of waiting at home.
            if (GetDistance(owner) > 18f)
            {
                TeleportBehindOwner(owner);
                Log.Out("[K9] " + DogName + " teleport-followed vehicle.");
            }
            IssueStop();
            return;
            // A zombie is on the dog itself: fall through and fight.
        }
        else if (vehicleState == 0 && ownerWasInVehicle)
        {
            ownerWasInVehicle = false;
            Log.Out("[K9] " + DogName + " owner left vehicle, running back.");
            K9Manager.Notify(owner, DogName + " 看到你下车，跑回你身边了。");
            StartRecall();
        }
        else if (vehicleState < 0 && !vehicleFallbackLogged)
        {
            vehicleFallbackLogged = true;
            Log.Out("[K9] vehicle state probe inconclusive (" + vehicleDesc +
                    "); fallback = owner-speed heuristic + 40m teleport leash.");
        }

        // Commanded (G-key) target expiry.
        bool commandedActive = commandedTarget != null &&
                               now < commandedUntil && commandedTarget.IsAlive();
        if (!commandedActive && commandedTarget != null)
        {
            if (GetAttackTarget() == commandedTarget)
            {
                try { SetAttackTarget(null, 0); } catch (Exception) { }
            }
            commandedTarget = null;
            commandedUntil = -1f;
        }
        bool combatSuppressed = now < suppressCombatUntil && !commandedActive;

        // Protect-owner priority: owner just took damage, or a zombie
        // is already on the owner -> that zombie becomes our target.
        // Skipped while a come/make-way order is being obeyed, and
        // while a G-key order is active (owner's explicit target wins).
        bool ownerHurt = lastOwnerHealth >= 0 && owner.Health < lastOwnerHealth;
        lastOwnerHealth = owner.Health;
        // One zombie scan per tick feeds protect-owner, the
        // three-level bark alert and guard-alert crouch.
        EntityAlive threat = ScanZombies(owner, ownerHurt, now);
        // v2.0.0 WoW-style Assist: in follow mode, attack whatever
        // the owner is attacking (hunter-pet assist stance).
        if (threat == null && Mode == ModeFollow && !combatSuppressed)
        {
            try
            {
                EntityAlive ownerTarget = owner.GetAttackTarget();
                if (ownerTarget != null && ownerTarget.IsAlive() &&
                    ownerTarget != this && GetDistance(ownerTarget) < 30f)
                    threat = ownerTarget;
            }
            catch (Exception) { }
        }
        if (combatSuppressed || commandedActive) threat = null;
        if (Stance == 2 && !commandedActive) threat = null; // Passive: never opens
        if (Stance == 1 && !ownerHurt && !commandedActive) threat = null; // Defensive: only when owner hurt
        DecideCrouch(owner, now);
        if (threat != null && (ownerHurt || GetDistance(owner) < 20f))
        {
            EntityAlive current = GetAttackTarget();
            if (current != threat)
            {
                SetAttackTarget(threat, 0);
                if (ownerHurt)
                    Log.Out("[K9] " + DogName + " protect-owner: target " +
                            threat.GetType().Name + " id=" + threat.entityId);
            }
        }

        // Combat: XML EAI handles approach/attack; we add rhythm.
        EntityAlive target = GetAttackTarget();
        if (target != null && target.IsAlive())
        {
            bool isCommanded = commandedActive && target == commandedTarget;
            if (combatSuppressed)
            {
                // Come / make-way order: drop the fight (the XML
                // AITarget may re-acquire; suppression window keeps
                // clearing it until the dog is out of the way).
                SetAttackTarget(null, 0);
            }
            else if (isCommanded && GetDistance(owner) > 55f)
            {
                // Hard cap on a G-key order: never drag the dog
                // halfway across the map away from its owner.
                Log.Out("[K9] " + DogName + " commanded attack cancelled: too far from owner.");
                commandedTarget = null;
                commandedUntil = -1f;
                SetAttackTarget(null, 0);
            }
            else if (!isCommanded && Mode == ModeFollow &&
                     GetDistance(owner) > CombatLeashDistance)
            {
                SetAttackTarget(null, 0);
            }
            else
            {
                if (isCommanded &&
                    K9Manager.ClassifyTarget(target, this) == "hostileAnimal" &&
                    GetDistance(target) > 2.4f)
                {
                    // XML approach task is class-filtered to zombies,
                    // so chase a commanded hostile animal manually;
                    // close-in biting is left to EAI (field-test point).
                    IssueMove(target.position, 1.05f, true);
                    return;
                }
                CombatRhythm(owner, target, now);
                return;
            }
        }
        retreatUntil = -1f;

        float dist = GetDistance(owner);

        // v1.4.0 make-way override (End key / auto unblock): move
        // behind the owner, tracking the owner while they push
        // through the doorway, then resume the previous mode.
        if (now < wayUntil)
        {
            Vector3 lookW = FlatLook(owner);
            Vector3 sideW = new Vector3(lookW.z, 0f, -lookW.x);
            Vector3 wayDest = owner.position - lookW * 2.2f +
                              sideW * (0.9f * waySideSign);
            if (Vector3.Distance(position, wayDest) < 0.55f &&
                ownerSpeed < 0.6f)
            {
                IssueStop();
                SitTarget = 1f;
            }
            else
            {
                IssueMove(wayDest, 1.0f, true);
                TryObstacleHop(owner, wayDest, now);
            }
            return;
        }

        // v1.4.0 automatic unblock, strengthened: the old logic only
        // sidestepped in follow mode. Now, in any mode, if the dog
        // stays right in front of a moving owner for ~0.7s (classic
        // doorway block), it makes way behind the owner by itself.
        // Not while recalling (it is supposed to come to the owner)
        // and with a cooldown so it cannot oscillate.
        if (now >= recallUntil && ownerSpeed > 0.5f && dist < 2.6f)
        {
            Vector3 lookB = FlatLook(owner);
            Vector3 toDogB = position - owner.position;
            toDogB.y = 0f;
            if (toDogB.sqrMagnitude > 0.01f &&
                Vector3.Dot(toDogB.normalized, lookB) > 0.5f)
            {
                blockedSeconds += dt;
                if (blockedSeconds > 0.7f && now >= nextAutoWayTime)
                {
                    blockedSeconds = 0f;
                    nextAutoWayTime = now + 8f;
                    Log.Out("[K9] " + DogName + " auto make-way: blocking owner's path.");
                    MakeWay(owner);
                    return;
                }
            }
            else
            {
                blockedSeconds = 0f;
            }
        }
        else
        {
            blockedSeconds = 0f;
        }

        if (Mode == ModeStay || Mode == ModeGuard)
        {
            // Guard alert: zombie near the post -> hold position in
            // a low alert posture instead of patrolling/sitting.
            if (CrouchTarget > 0f &&
                Vector3.Distance(position, GuardPosition) <= 6f)
            {
                IssueStop();
                return;
            }
            GuardPatrol(now);
            return;
        }

        // Follow mode.
        if (dist > TeleportDistance)
        {
            // v1.4.0 vehicle fallback: probe inconclusive but the
            // owner is moving far faster than a sprinting player
            // (vehicle / fast travel). Wait instead of teleporting
            // behind a moving car every 40m; once the owner slows
            // down (parked / arrived) the normal teleport fires.
            // The 140m cap guarantees the dog is never lost for good.
            if (vehicleState < 0 && ownerSpeed > 9f && dist < 140f)
            {
                IssueStop();
                return;
            }
            TeleportBehindOwner(owner);
            recallUntil = -1f;
            return;
        }

        bool recalling = now < recallUntil;
        if (recalling && dist < 3.2f) recallUntil = -1f;

        // Don't block the owner's path: if we are right in front of a
        // moving owner, sidestep out of the way first.
        if (!recalling && ownerSpeed > 0.6f && dist < 2.2f)
        {
            Vector3 look = FlatLook(owner);
            Vector3 toDog = position - owner.position;
            toDog.y = 0f;
            if (toDog.sqrMagnitude > 0.01f &&
                Vector3.Dot(toDog.normalized, look) > 0.45f)
            {
                Vector3 side = new Vector3(look.z, 0f, -look.x);
                float sideSign = Vector3.Dot(toDog, side) >= 0f ? 1f : -1f;
                Vector3 stepAside = owner.position + side * (2.3f * sideSign) - look * 0.6f;
                IssueMove(stepAside, 0.85f, true);
                idleState = 0;
                return;
            }
        }

        // v1.6.0 free roam: within 10m of the owner the dog wanders
        // freely (sniff, sit, stroll) instead of sticking to heel.
        // Beyond 10m it catches up; recall still comes right to heel.
        if (!recalling && dist <= 6f && CrouchTarget <= 0f && ownerSpeed < 0.8f)
        {
            if (AlertLevel >= 2) { IssueStop(); return; }
            if (idleState == 1)
            {
                if (Vector3.Distance(position, idleDest) < 0.9f || now > idleUntil)
                {
                    idleState = 0;
                    nextIdleActionTime = now + Rand(2f, 5f);
                    IssueStop();
                }
                else { IssueMove(idleDest, 0.45f, false); CheckStuck(owner); }
                return;
            }
            IssueStop();
            stuckSeconds = 0f;
            if (ownerStillSeconds > 2.5f) SitTarget = 1f;
            if (now >= nextIdleActionTime)
            {
                float angle = Rand(0f, 6.283f);
                float rr = Rand(0f, 1f); float radius = 1f + rr * rr * 3.5f; // weighted close: mostly 1-3m
                idleDest = owner.position + new Vector3(
                    Mathf.Cos(angle) * radius, 0f, Mathf.Sin(angle) * radius);
                idleDest.y = position.y;
                idleState = 1;
                idleUntil = now + Rand(6f, 10f);
            }
            return;
        }

        Vector3 dest = FollowDestination(owner, recalling);
        if (!hasSmoothedDest)
        {
            smoothedDest = dest;
            hasSmoothedDest = true;
        }
        else
        {
            // Smooth destination changes so turns look like a dog
            // swinging around, not a turret snapping to a point.
            // v1.3.0: time-constant smoothing (per-second, not
            // per-tick) so it feels the same at any tick rate.
            float tau = recalling ? 0.15f : 0.38f;
            float alpha = 1f - Mathf.Exp(-dt / tau);
            smoothedDest = Vector3.Lerp(smoothedDest, dest, alpha);
            smoothedDest.y = dest.y;
        }

        float destDist = Vector3.Distance(position, smoothedDest);
        bool ownerSettled = ownerStillSeconds > 2.5f && !recalling;

        if (recalling || destDist > 0.85f || dist > FollowStartDistance)
        {
            idleState = 0;
            settleStartTime = -1f;
            float frac;
            if (recalling)
                frac = dist > 12f ? 1.15f : 1.0f;
            else
            {
                // Elastic pace: amble when close, trot to keep up,
                // run when left behind or owner sprinting.
                frac = 0.38f + dist * 0.055f + ownerSpeed * 0.07f;
                if (frac < 0.42f) frac = 0.42f;
                if (frac > 1.12f) frac = 1.12f;
            }
            // v1.4.0 stealth follow: owner crouching -> low posture
            // and a capped pace close in (still hurries to catch up
            // from far, then goes quiet).
            if (CrouchTarget > 0f && !recalling && dist < 10f && frac > 0.55f)
                frac = 0.55f;
            // v1.3.0 arrival braking: ease off as the spot gets
            // close (only when the owner is slowing/stopped, so we
            // don't fall behind a moving owner), instead of running
            // full pace into the spot and stopping dead.
            if (!recalling && ownerSpeed < 0.8f)
            {
                float brake = Mathf.Clamp(destDist / 2.4f, 0.32f, 1f);
                frac *= brake;
            }
            IssueMove(smoothedDest, frac, recalling);
            CheckStuck(owner);
            TryObstacleHop(owner, smoothedDest, now);
            return;
        }

        // Arrived. Owner still moving slowly: just hold, don't jitter.
        if (!ownerSettled)
        {
            IssueStop();
            stuckSeconds = 0f;
            return;
        }

        IdleMicroActions(owner, smoothedDest, now);
    }

    private Vector3 FlatLook(EntityPlayer owner)
    {
        Vector3 look = owner.GetLookVector();
        look.y = 0f;
        if (look.sqrMagnitude < 0.01f) look = Vector3.forward;
        look.Normalize();
        return look;
    }

    private void TrackOwnerMotion(EntityPlayer owner, float dt)
    {
        if (hasLastOwnerPos)
        {
            float moved = Vector3.Distance(owner.position, lastOwnerPos);
            float speed = moved / dt;
            ownerSpeed = ownerSpeed * 0.6f + speed * 0.4f;
            if (speed < 0.35f) ownerStillSeconds += dt;
            else ownerStillSeconds = 0f;
        }
        lastOwnerPos = owner.position;
        hasLastOwnerPos = true;
    }

    private void IgnoreCollisionWithOwner(EntityPlayer owner)
    {
        // A real dog doesn't shove its owner around. Evidence: public
        // V3.2 pet modlet uses GetComponentsInChildren<Collider>(true)
        // + Physics.IgnoreCollision for exactly this.
        if (collisionIgnoredForEntityId == owner.entityId) return;
        try
        {
            Collider[] mine = GetComponentsInChildren<Collider>(true);
            Collider[] owners = owner.GetComponentsInChildren<Collider>(true);
            if (mine == null || owners == null) return;
            for (int i = 0; i < mine.Length; i++)
                for (int j = 0; j < owners.Length; j++)
                    if (mine[i] != null && owners[j] != null)
                        Physics.IgnoreCollision(mine[i], owners[j], true);
            collisionIgnoredForEntityId = owner.entityId;
        }
        catch (Exception) { }
    }

    /// <summary>
    /// v1.4.0 one zombie scan per tick: protect-owner threat
    /// (unchanged rules), three-level bark alert, alert posture.
    /// Sounds: only "wolfalert" / "wolfattack" are evidenced in our
    /// package (item SoundWarn/SoundAttack + whistle). No dog-bark
    /// sound name is documented in our sources, so levels differ by
    /// repetition/rhythm and message, not invented sound names:
    ///   L1 low growl: zombie within 25m of owner -> single alert
    ///      sound, log only, 20s cooldown (ears/head up in pose).
    ///   L2 bark: zombie within 14m of owner or targeting owner
    ///      -> double bark + direction message, 12s cooldown.
    ///   L3 frenzied: owner just hurt, zombie within 6m of owner,
    ///      or 3+ zombies within 12m -> attack snarl + rapid barks
    ///      + urgent message, 15s cooldown.
    /// Escalation to a higher level barks immediately; same/lower
    /// level respects the cooldown so it never becomes noise.
    /// </summary>
    private EntityAlive ScanZombies(EntityPlayer owner, bool ownerHurt, float now)
    {
        AlertLevel = 0;
        EntityAlive threat = null;
        try
        {
            if (world == null || world.Entities == null ||
                world.Entities.dict == null) return null;
            EntityAlive bestTargeting = null;
            float bestTargetingDist = 18f;
            EntityAlive closeToOwner = null;
            float closeToOwnerDist = 5f;
            EntityAlive nearestToOwner = null;
            float nearestToOwnerDist = 999f;
            int packClose = 0;
            foreach (KeyValuePair<int, Entity> pair in world.Entities.dict)
            {
                EntityAlive e = pair.Value as EntityAlive;
                if (e == null || !e.IsAlive() || e == this) continue;
                string typeName = e.GetType().Name;
                if (typeName.IndexOf("Zombie", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                float dOwner = e.GetDistance(owner);
                if (dOwner < nearestToOwnerDist)
                {
                    nearestToOwnerDist = dOwner;
                    nearestToOwner = e;
                }
                if (dOwner < 12f) packClose++;
                EntityAlive itsTarget = null;
                try { itsTarget = e.GetAttackTarget(); } catch (Exception) { }
                if (itsTarget == owner && dOwner < bestTargetingDist)
                {
                    bestTargeting = e;
                    bestTargetingDist = dOwner;
                }
                else if (dOwner < closeToOwnerDist)
                {
                    closeToOwner = e;
                    closeToOwnerDist = dOwner;
                }
            }
            threat = bestTargeting != null ? bestTargeting : closeToOwner;

            // Alert level from the nearest zombie to the owner
            // (guard duty: also consider zombies near the dog).
            float nearestDist = nearestToOwnerDist;
            EntityAlive nearest = nearestToOwner;
            if (nearest != null && (Mode == ModeStay || Mode == ModeGuard))
            {
                float dDog = nearest.GetDistance(this);
                if (dDog < nearestDist) nearestDist = dDog;
            }
            int level = 0;
            if (nearest != null)
            {
                if (nearestDist < 25f) level = 1;
                if (nearestDist < 14f || bestTargeting != null) level = 2;
                if (nearestDist < 6f || packClose >= 3 ||
                    (ownerHurt && nearestDist < 18f)) level = 3;
            }
            AlertLevel = level;
            if (level == 0) lastAlertBarkLevel = 0;
            if (nearest != null) AlertPosition = nearest.position;
            if (level > 0)
                MaybeBarkAlert(owner, level, nearest, nearestDist, now);
            return threat;
        }
        catch (Exception) { return threat; }
    }

    private string DirectionFromOwner(EntityPlayer owner, Vector3 pos)
    {
        Vector3 look = FlatLook(owner);
        Vector3 to = pos - owner.position;
        to.y = 0f;
        if (to.sqrMagnitude < 0.01f) return "身边";
        to.Normalize();
        float fwd = Vector3.Dot(to, look);
        Vector3 side = new Vector3(look.z, 0f, -look.x);
        float right = Vector3.Dot(to, side);
        string fb = fwd > 0.45f ? "前方" : (fwd < -0.45f ? "后方" : "");
        string lr = right > 0.45f ? "右侧" : (right < -0.45f ? "左侧" : "");
        if (fb.Length > 0 && lr.Length > 0) return fb + lr;
        if (fb.Length > 0) return fb;
        if (lr.Length > 0) return lr;
        return "附近";
    }

    private void MaybeBarkAlert(EntityPlayer owner, int level,
        EntityAlive zombie, float dist, float now)
    {
        float cooldown = level == 1 ? 20f : (level == 2 ? 12f : 15f);
        bool escalated = level > lastAlertBarkLevel;
        if (!escalated && now - lastAlertBarkTime < cooldown) return;
        if (now - lastAlertBarkTime < 2.5f) return; // absolute floor
        lastAlertBarkTime = now;
        lastAlertBarkLevel = level;
        string dir = DirectionFromOwner(owner, zombie.position);
        if (level == 1)
        {
            QueueBarks("wolfalert", 1, 0.45f, now);
            Log.Out("[K9] alert L1 growl: zombie " + dist.ToString("0") +
                    "m " + dir + " of owner");
        }
        else if (level == 2)
        {
            QueueBarks("wolfalert", 2, 0.42f, now);
            K9Manager.Notify(owner, "⚠ " + DogName + " 预警吠叫：" + dir +
                " 约" + dist.ToString("0") + "米有僵尸接近。");
            Log.Out("[K9] alert L2 bark: zombie " + dist.ToString("0") +
                    "m " + dir);
        }
        else
        {
            QueueBarks("wolfattack", 1, 0.3f, now);
            pendingBarks += 2;
            pendingBarkSound = "wolfalert";
            pendingBarkInterval = 0.3f;
            K9Manager.Notify(owner, "🚨 " + DogName + " 狂吠预警：" + dir +
                " 约" + dist.ToString("0") + "米，危险逼近，准备战斗！");
            Log.Out("[K9] alert L3 frenzied: zombie " + dist.ToString("0") +
                    "m " + dir);
        }
    }

    private void QueueBarks(string sound, int count, float interval, float now)
    {
        pendingBarkSound = sound;
        pendingBarks = count;
        pendingBarkInterval = interval;
        nextBarkTime = now;
        ProcessPendingBarks(now);
    }

    private void ProcessPendingBarks(float now)
    {
        if (pendingBarks <= 0 || now < nextBarkTime) return;
        pendingBarks--;
        nextBarkTime = now + pendingBarkInterval;
        // PlayOneShot(string) on the dog itself: same evidenced
        // call the whistle uses on the player (EntityAlive base).
        try { PlayOneShot(pendingBarkSound); } catch (Exception) { }
        if (pendingBarkSound == "wolfattack")
            pendingBarkSound = "wolfalert"; // snarl once, then barks
    }

    /// <summary>v1.4.0 crouch decision: stealth follow when the
    /// owner crouches (reflection probe; inconclusive = logged
    /// once, stealth crouch off), low alert posture on guard duty
    /// when a zombie is in the area but not yet engaged. Combat
    /// always stands tall.</summary>
    private void DecideCrouch(EntityPlayer owner, float now)
    {
        CrouchTarget = 0f;
        EntityAlive target = GetAttackTarget();
        if (target != null && target.IsAlive()) return;
        if (Mode == ModeStay || Mode == ModeGuard)
        {
            if (AlertLevel >= 1) CrouchTarget = 1f;
            return;
        }
        string desc;
        int crouching = K9Manager.ProbeOwnerCrouching(owner, out desc);
        if (crouching == 1)
        {
            CrouchTarget = 1f;
        }
        else if (crouching < 0 && !crouchFallbackLogged)
        {
            crouchFallbackLogged = true;
            Log.Out("[K9] owner crouch probe inconclusive (" + desc +
                    "); stealth-follow crouch OFF, guard-alert crouch still active. " +
                    "Check k9 diag crouch line in the field.");
        }
    }

    /// <summary>
    /// v1.4.0 obstacle jump. No wolf jump animation or entity jump
    /// API is evidenced in our sources, so: when the dog is trying
    /// to move but barely progressing (fence/ledge between it and
    /// the destination, owner higher or destination well ahead),
    /// first try a real velocity via the reflected motion/velocity
    /// member; if that member does not exist, do a short logged
    /// hop (up + toward destination) instead of waiting for the
    /// 8s stuck-teleport. Pose component plays a jump arc and
    /// fires an animator jump trigger if the wolf rig has one
    /// (parameter names are logged at discovery).
    /// </summary>
    private void TryObstacleHop(EntityPlayer owner, Vector3 dest, float now)
    {
        if (now < nextHopTime) return;
        if (stuckSeconds < 2.2f) return;
        float destDist = Vector3.Distance(position, dest);
        if (destDist < 1.5f) return;
        bool ownerHigher = owner != null &&
                           owner.position.y > position.y + 0.5f;
        if (!ownerHigher && destDist < 4f) return;
        Vector3 toDest = dest - position;
        toDest.y = 0f;
        if (toDest.sqrMagnitude < 0.01f) return;
        toDest.Normalize();
        nextHopTime = now + 4f;
        stuckSeconds = 0f;
        JumpPulseTime = now;
        string desc;
        Vector3 velocity = toDest * 3.2f + Vector3.up * 4.6f;
        bool realJump = K9Manager.TryApplyJumpVelocity(this, velocity, out desc);
        if (!realJump)
        {
            // Hop fallback: lift over the obstacle toward the goal.
            // Small enough not to clip through ceilings in most
            // doorways; the stuck-teleport remains the last resort.
            SetPosition(position + toDest * 1.15f + Vector3.up * 1.05f);
            hasLastSelfPos = false;
        }
        if (!hopMethodLogged)
        {
            hopMethodLogged = true;
            Log.Out("[K9] obstacle jump method: " +
                    (realJump ? "real velocity via " + desc
                              : "hop fallback (" + desc + ")"));
        }
        Log.Out("[K9] " + DogName + " obstacle jump (" +
                (realJump ? "velocity" : "hop") + ") destDist=" +
                destDist.ToString("0.0") + " ownerHigher=" + ownerHigher);
    }

    private void CombatRhythm(EntityPlayer owner, EntityAlive target, float now)
    {
        float targetDist = GetDistance(target);

        // Bite-and-back: after closing in, briefly fall back towards
        // the owner instead of standing in the zombie's face.
        if (now < retreatUntil)
        {
            Vector3 back = FollowDestination(owner, false);
            IssueMove(back, 0.9f, true);
            return;
        }
        if (targetDist < 1.7f && now >= nextRetreatTime)
        {
            retreatUntil = now + Rand(0.8f, 1.3f);
            nextRetreatTime = now + Rand(4.5f, 7.5f);
            return;
        }

        // Pounce burst: from a few metres out, charge in fast.
        // v1.3.0: acceleration curve over ~0.45s (0.85 -> 1.25)
        // instead of instant full speed, and keep steering at the
        // target during the burst so it doesn't run past a turn.
        if (pounceStartTime > 0f && now - pounceStartTime < 0.9f &&
            targetDist > 1.6f)
        {
            float t = Mathf.Clamp01((now - pounceStartTime) / 0.45f);
            float frac = 0.85f + 0.55f * t * t; // WoW Dash-style charge
            IssueMove(target.position, frac, true);
            return;
        }
        pounceStartTime = -1f;
        if (targetDist > 3.5f && targetDist < 9f && now >= nextPounceTime)
        {
            nextPounceTime = now + Rand(5f, 7f);
            pounceStartTime = now;
            IssueMove(target.position, 0.85f, true);
            return;
        }
        // Otherwise let the XML EAI approach/attack run untouched.
    }

    private void IdleMicroActions(EntityPlayer owner, Vector3 settleSpot, float now)
    {
        // Alert level 2+: stand and face the danger (head/ears in
        // the pose component), no sitting or sniffing around.
        if (AlertLevel >= 2)
        {
            idleState = 0;
            settleStartTime = -1f;
            IssueStop();
            return;
        }
        // Owner settled, dog at its spot: behave like a dog, not a
        // statue. Sniff-wander a step or two, come back, look at the
        // owner, pause. Movement only (wolf idle anim plays itself);
        // no invented animation states.
        if (idleState == 1)
        {
            settleStartTime = -1f;
            if (Vector3.Distance(position, idleDest) < 0.45f || now > idleUntil)
            {
                idleState = 2;
                idleUntil = now + Rand(3f, 5f);
                IssueStop();
            }
            else
            {
                IssueMove(idleDest, 0.30f, false);
            }
            return;
        }
        if (idleState == 2)
        {
            if (Vector3.Distance(position, settleSpot) > 0.8f)
            {
                IssueMove(settleSpot, 0.38f, false);
                if (now > idleUntil + 4f) idleState = 0;
            }
            else
            {
                IssueStop();
                if (now > idleUntil)
                {
                    idleState = 0;
                    nextIdleActionTime = now + Rand(5f, 11f);
                }
            }
            return;
        }

        IssueStop();
        stuckSeconds = 0f;
        // Signature pose: sit at the owner's feet, head up, looking
        // out the same way (reference: blood-moon rooftop). Sit for
        // a good while before any sniff-wander micro-action.
        SitTarget = 1f;
        if (settleStartTime < 0f) settleStartTime = now;
        if (now - settleStartTime < 8f) return;
        if (now < nextIdleActionTime) return;

        float roll = Rand(0f, 1f);
        if (roll < 0.55f)
        {
            // Sniff around near the settle spot.
            float angle = Rand(0f, 6.283f);
            float radius = Rand(1.0f, 2.6f);
            idleDest = settleSpot + new Vector3(
                Mathf.Cos(angle) * radius, 0f, Mathf.Sin(angle) * radius);
            idleDest.y = position.y;
            idleState = 1;
            idleUntil = now + Rand(3f, 5f);
        }
        else if (roll < 0.8f)
        {
            // Turn to look at the owner (small step towards them).
            Vector3 toOwner = owner.position - position;
            toOwner.y = 0f;
            if (toOwner.sqrMagnitude > 0.04f)
            {
                idleDest = position + toOwner.normalized * 0.45f;
                idleState = 1;
                idleUntil = now + 2f;
            }
            else
            {
                nextIdleActionTime = now + Rand(4f, 8f);
            }
        }
        else
        {
            // Just rest a while longer.
            nextIdleActionTime = now + Rand(6f, 12f);
        }
    }

    private void GuardPatrol(float now)
    {
        // Stay/guard: hold the spot, but patrol a small circle and
        // pause, instead of freezing. Combat is handled before this
        // (XML AITarget + protect-owner), and the leash back to the
        // guard spot still applies after a fight.
        float homeDist = Vector3.Distance(position, GuardPosition);
        if (homeDist > 6f)
        {
            idleState = 0;
            IssueMove(GuardPosition, 0.8f, false);
            return;
        }
        if (idleState == 1)
        {
            if (Vector3.Distance(position, idleDest) < 0.45f || now > idleUntil)
            {
                idleState = 0;
                nextIdleActionTime = now + Rand(6f, 13f);
                IssueStop();
            }
            else
            {
                IssueMove(idleDest, 0.34f, false);
            }
            return;
        }
        IssueStop();
        SitTarget = 1f; // sit and watch the guard spot between patrols
        if (now < nextIdleActionTime) return;
        float angle = Rand(0f, 6.283f);
        float radius = Rand(1.5f, 3.8f);
        idleDest = GuardPosition + new Vector3(
            Mathf.Cos(angle) * radius, 0f, Mathf.Sin(angle) * radius);
        idleDest.y = position.y;
        idleState = 1;
        idleUntil = now + Rand(4f, 7f);
    }

    private Vector3 FollowDestination(EntityPlayer owner, bool recalling)
    {
        // Side-behind the owner while moving; beside the owner when
        // settled (like a dog sitting at heel). Never in front, never
        // inside the owner's collision box.
        Vector3 look = FlatLook(owner);
        Vector3 side = new Vector3(look.z, 0f, -look.x);
        if (recalling)
            return owner.position - look * 1.4f + side * 1.3f;
        if (CrouchTarget > 0f)
            return owner.position - look * 1.2f + side * 1.0f;
        if (ownerStillSeconds > 2.5f)
            return owner.position + side * 1.9f - look * 0.25f;
        float back = 1.7f + Mathf.Clamp(ownerSpeed * 0.25f, 0f, 1.1f);
        return owner.position - look * back + side * 1.35f;
    }

    private void CheckStuck(EntityPlayer owner)
    {
        float moved = Vector3.Distance(position, lastStuckCheckPos);
        lastStuckCheckPos = position;
        // v1.8.1 indoor pathing: dog may keep moving yet make no
        // progress toward owner (circling in a room / stuck at a
        // door). If distance to owner is not shrinking, teleport.
        float ownerDist = GetDistance(owner);
        if (ownerDist > 6f && lastOwnerDist > 0f &&
            ownerDist > lastOwnerDist - 0.15f)
        {
            noProgressSeconds += tickDt;
            if (noProgressSeconds >= 4f)
            {
                noProgressSeconds = 0f;
                stuckSeconds = 0f;
                Log.Out("[K9] " + DogName + " no progress toward owner (indoor pathing), teleporting.");
                TeleportBehindOwner(owner);
                lastOwnerDist = -1f;
                return;
            }
        }
        else noProgressSeconds = 0f;
        lastOwnerDist = ownerDist;
        if (moved < 0.04f)
        {
            stuckSeconds += tickDt;
            if (stuckSeconds >= 2f)
            {
                stuckSeconds = 0f;
                TeleportBehindOwner(owner);
            }
        }
        else
        {
            stuckSeconds = 0f;
        }
    }

    public void TeleportBehindOwner(EntityPlayer owner)
    {
        Vector3 look = owner.GetLookVector();
        look.y = 0f;
        if (look.sqrMagnitude < 0.01f) look = Vector3.forward;
        look.Normalize();
        Vector3 dest = owner.position - look * 2.5f;
        SetPosition(dest + Vector3.up * 0.25f);
        IssueStop();
        currentFrac = 0f;
        hasSmoothedDest = false;
        hasLastSelfPos = false;
        Log.Out("[K9] " + DogName + " teleported to owner.");
    }

    private void TryAdoptNearestPlayer()
    {
        // Dogs spawned without the ticket action (kennel block, console
        // `se`) bond to the nearest player, respecting the 1-dog limit.
        if (adoptChecked) return;
        List<EntityPlayer> players = K9Manager.GetOnlinePlayers(world);
        EntityPlayer nearest = null;
        float best = AdoptDistance;
        for (int i = 0; i < players.Count; i++)
        {
            if (players[i].IsDead()) continue;
            float d = GetDistance(players[i]);
            if (d < best)
            {
                best = d;
                nearest = players[i];
            }
        }
        if (nearest == null) return;

        adoptChecked = true;
        if (K9Manager.FindDogOf(world, K9Manager.GetPersistentId(nearest), entityId) != null)
        {
            Log.Warning("[K9] " + nearest.EntityName + " already has a dog; extra dog removed.");
            K9Manager.Notify(nearest, "你已经有一只黑背了，多余的这只被送走了。");
            MarkToUnload();
            return;
        }
        BindOwner(nearest);
        K9Manager.Notify(nearest, DogName + " 已与你绑定，战斗伙伴就位。起名：控制台 k9 name 小黑。热键指挥：Home 过来 / PgUp 跟随 / PgDn 待命 / H 口哨召回 / End 让路 / G 攻击准星指向的僵尸。发现僵尸接近它会吠叫预警。");
    }

    private static float lastDamageLogTime = -100f;

    private void LogDamage(string verdict, Entity attacker, int attackerId, int strength)
    {
        // Throttled: turret fire is many hits/sec; one line per 5s is
        // enough to identify the damage path in the log.
        float now = Time.time;
        if (now - lastDamageLogTime < 5f) return;
        lastDamageLogTime = now;
        Log.Out("[K9] dog damage " + verdict + ": attacker=" +
                (attacker != null ? attacker.GetType().Name + " id=" + attacker.entityId
                                  : "none (sourceEntityId=" + attackerId + ")") +
                " strength=" + strength + " hp=" + Health + " owner=" + OwnerPersistentId);
    }

    public override int DamageEntity(DamageSource _damageSource, int _strength,
        bool _criticalHit, float _impulseScale)
    {
        // v1.0.2 field bug: dog (and owner) shot dead by the owner's
        // own auto turrets seconds after summoning, despite the M2
        // source filter (EntityTurret / no-attacker / owner). The log
        // proved powered-turret damage is credited to the turret
        // OWNER ("killed by <self>"), and the owner-id comparison
        // evidently did not save the dog. So invert the rule: a K9
        // dog can ONLY be hurt by zombies and wild hostile animals.
        // Players, turrets (junk + powered), traps, falls, fire and
        // every other source are blocked, owner-bound or not.
        int attackerId = _damageSource != null ? _damageSource.getEntityId() : -1;
        Entity attacker = attackerId > 0 && world != null
            ? world.GetEntity(attackerId) : null;

        bool hostileCreature = false;
        if (attacker != null && !(attacker is EntityK9Shepherd))
        {
            string typeName = attacker.GetType().Name;
            if (typeName.IndexOf("Zombie", StringComparison.OrdinalIgnoreCase) >= 0)
                hostileCreature = true;
            else if (attacker is EntityEnemyAnimal)
                hostileCreature = true; // wild wolf/bear/etc.
        }

        if (!hostileCreature)
        {
            LogDamage("BLOCKED", attacker, attackerId, _strength);
            return 0;
        }
        LogDamage("allowed", attacker, attackerId, _strength);
        return base.DamageEntity(_damageSource, _strength, _criticalHit, _impulseScale);
    }

    public override void Write(PooledBinaryWriter _bw, StreamModeWrite _eStreamMode)
    {
        base.Write(_bw, _eStreamMode);
        _bw.Write(SaveMagic);
        _bw.Write(OwnerPersistentId ?? "");
        _bw.Write(OwnerEntityId);
        _bw.Write(Mode);
        _bw.Write(DogName ?? "Sam");
        _bw.Write(GuardPosition.x);
        _bw.Write(GuardPosition.y);
        _bw.Write(GuardPosition.z);
    }

    public override void Read(byte _version, PooledBinaryReader _br, StreamModeRead _eStreamMode)
    {
        base.Read(_version, _br, _eStreamMode);
        try
        {
            int magic = _br.ReadInt32();
            if (magic != SaveMagic) return;
            OwnerPersistentId = _br.ReadString();
            OwnerEntityId = _br.ReadInt32();
            Mode = _br.ReadInt32();
            DogName = _br.ReadString();
            GuardPosition = new Vector3(_br.ReadSingle(), _br.ReadSingle(), _br.ReadSingle());
            if (string.IsNullOrEmpty(DogName)) DogName = DefaultDogName;
            adoptChecked = HasOwner;
            SyncCustomVars();
            try { SetEntityName(DogName); } catch (Exception) { }
            Log.Out("[K9] loaded dog " + DogName + " owner=" + OwnerPersistentId);
        }
        catch (Exception ex)
        {
            Log.Warning("[K9] Read owner data failed (old save?): " + ex.Message);
        }
    }
}
