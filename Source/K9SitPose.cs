using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// v1.1.0 sit pose: the signature "owner stops, shepherd sits at
/// his feet" moment from the reference art (blood-moon rooftop,
/// dog sitting beside the survivor, head up, ears erect).
///
/// The vanilla wolf Animator's parameter names are not publicly
/// documented, so this does two things, in order:
///  1. If the Animator has a bool parameter whose name contains
///     "sit", drive it (real animation wins).
///  2. Otherwise apply a procedural sit in LateUpdate (after the
///     Animator has posed the skeleton): hips drop and shift back,
///     spine pitches up, head counter-pitches to stay level and
///     alert, front legs counter-rotate to stay vertical, hind
///     thighs fold. Rotations are applied in WORLD space around
///     the dog's right axis, so unknown bone local axes don't
///     matter. Blend 0..1 is smoothed, so sitting down and
///     standing up are gradual, not pops.
///
/// Bones are found by name keywords at runtime and logged once;
/// if the rig names don't match, the pose quietly does nothing
/// (dog just stands at heel) instead of breaking the model.
///
/// v1.4.0 additions (combat-companion motion, all procedural on
/// top of the wolf rig; animator jump/crouch parameters are used
/// instead when the rig actually has them, names logged):
///  - gait tiers: walk/trot/run animator speed matched to real
///    ground speed with wider, smoother scaling
///  - turn lean + acceleration pitch while moving
///  - crouch/prone low posture (stealth follow, guard alert)
///  - alert ears + head toward the danger (bark-alert levels)
///  - micro-actions: panting after exertion (jaw/head bob),
///    head shake at rest, slow breathing while sitting/crouched
///  - obstacle-jump arc (hips lift + pitch) on JumpPulseTime
/// </summary>
public class K9SitPose : MonoBehaviour
{
    public EntityK9Shepherd Dog;

    private float blend;
    private bool discovered;
    private bool logged;
    private Transform hips;
    private readonly List<Transform> spineBones = new List<Transform>();
    private Transform neckOrHead;
    private readonly List<Transform> frontLegBones = new List<Transform>();
    private readonly List<Transform> hindThighBones = new List<Transform>();
    private readonly List<Transform> hindShinBones = new List<Transform>();
    private float bodyHeight = 0.9f;
    private Animator animator;
    private string sitParamName;
    private float headYaw;          // smoothed head turn towards owner
    private float gaitScale = 1f;   // smoothed animator.speed
    // v1.4.0 pose state
    private float crouchBlend;
    private readonly List<Transform> earBones = new List<Transform>();
    private Transform jawBone;
    private string jumpParamName;
    private bool jumpParamIsTrigger;
    private string crouchParamName;
    private float lastJumpPulseHandled = -1f;
    private Vector3 lastForward = Vector3.forward;
    private bool hasLastForward;
    private float yawRateSmooth;
    private float leanSmooth;
    private float lastSpeed;
    private float accelPitchSmooth;
    private float alertBlend;
    private float pantUntil = -1f;
    private float nextShakeTime = 18f;
    private float shakeStartTime = -10f;

    private void LateUpdate()
    {
        try
        {
            if (Dog == null) return;
            if (!discovered) Discover();
            UpdateGaitScale();
            // Crouch (stealth/guard alert) and high alert override
            // sitting: a combat companion does not sit in danger.
            float crouchTarget = Dog.CrouchTarget;
            float crouchRate = crouchTarget > crouchBlend ? 2.2f : 2.8f;
            crouchBlend = Mathf.MoveTowards(crouchBlend, crouchTarget,
                                            Time.deltaTime * crouchRate);
            alertBlend = Mathf.MoveTowards(alertBlend,
                Dog.AlertLevel > 0 ? 1f : 0f, Time.deltaTime * 3f);
            SetAnimatorCrouch(crouchTarget > 0.5f);
            float target = (crouchTarget > 0.5f || Dog.AlertLevel >= 2)
                ? 0f : Dog.SitTarget;
            // v1.3.0: sit down slower than standing up, with an
            // ease-in-out curve instead of linear (linear read as
            // mechanical). Dogs lower themselves, then spring up.
            float rate = target > blend ? 0.85f : 1.5f;
            blend = Mathf.MoveTowards(blend, target, Time.deltaTime * rate);
            bool sitting = blend > 0.001f || target > 0f;
            if (!sitting) SetAnimatorSit(false);
            else SetAnimatorSit(target > 0.5f);
            if (hips == null && spineBones.Count == 0 && neckOrHead == null)
                return;
            float eased = blend * blend * (3f - 2f * blend); // smoothstep
            float crouchEased = crouchBlend * crouchBlend *
                                (3f - 2f * crouchBlend);
            // Order: locomotion lean, crouch, sit, jump arc, head,
            // ears/micro. All world-space, cumulative after Animator.
            ApplyLocomotionLean();
            if (crouchParamName == null && crouchEased > 0.001f)
                ApplyCrouchPose(crouchEased);
            if (sitParamName == null && eased > 0.001f)
                ApplyPose(eased);
            ApplyJumpArc();
            ApplyHeadLook(Mathf.Max(eased, alertBlend));
            ApplyMicroActions(eased, crouchEased);
        }
        catch (Exception ex)
        {
            if (!logged)
            {
                logged = true;
                Log.Warning("[K9] sit pose error: " + ex.Message);
            }
        }
    }

    /// <summary>v1.3.0 gait matching: the wolf walk/run cycle is
    /// authored for one ground speed; at our elastic follow pace
    /// (0.3x-1.25x aggro) feet slide. Scale Animator.speed by the
    /// dog's real ground speed while moving (never while attacking
    /// or sitting, so bite/idle timing is untouched). Unity API;
    /// if the game drives animator.speed itself this is neutral.</summary>
    private void UpdateGaitScale()
    {
        if (animator == null) return;
        float want = 1f;
        try
        {
            float speed = Dog.ActualSpeed;
            bool fighting = Dog.GetAttackTarget() != null;
            if (!fighting && Dog.SitTarget <= 0f && speed > 0.25f)
            {
                // v1.4.0 gait tiers matched to real ground speed:
                // walk cycle slowed, trot near native, run stretched
                // a little. Piecewise-linear so tier changes blend
                // instead of popping; clamped against cartoon speed.
                if (speed < 1.4f)
                    want = 0.78f + speed * 0.10f;          // walk
                else if (speed < 3.2f)
                    want = 0.92f + (speed - 1.4f) * 0.09f; // trot
                else
                    want = 1.08f + (speed - 3.2f) * 0.05f; // run
                want = Mathf.Clamp(want, 0.78f, 1.30f);
                if (Dog.CrouchTarget > 0f) want *= 0.9f; // stealth creep
            }
        }
        catch (Exception) { }
        gaitScale = Mathf.MoveTowards(gaitScale, want, Time.deltaTime * 2.4f);
        try { animator.speed = gaitScale; } catch (Exception) { }
    }

    /// <summary>v1.3.0: while sitting at heel, turn the head
    /// towards the owner (clamped, smoothed) instead of staring
    /// rigidly forward. World-space yaw on the neck/head bone.</summary>
    private void ApplyHeadLook(float eased)
    {
        if (neckOrHead == null) return;
        if (eased < 0.3f && Dog.AlertLevel == 0)
        {
            headYaw = Mathf.MoveTowards(headYaw, 0f, Time.deltaTime * 60f);
            if (Mathf.Abs(headYaw) > 0.05f)
                neckOrHead.rotation =
                    Quaternion.AngleAxis(headYaw, Vector3.up) * neckOrHead.rotation;
            return;
        }
        float wantYaw = 0f;
        try
        {
            // Danger first: head (and ears, in micro-actions) turn
            // toward the alert zombie; otherwise glance at owner
            // while sitting at heel.
            Vector3 lookPos;
            bool haveLookPos = false;
            if (Dog.AlertLevel > 0)
            {
                lookPos = Dog.AlertPosition;
                haveLookPos = true;
            }
            else
            {
                EntityPlayer owner = Dog.GetOwner();
                lookPos = owner != null ? owner.position : Dog.position;
                haveLookPos = owner != null && eased > 0.3f;
            }
            if (haveLookPos)
            {
                Vector3 toOwner = lookPos - Dog.position;
                toOwner.y = 0f;
                Vector3 fwd = transform.forward;
                fwd.y = 0f;
                if (toOwner.sqrMagnitude > 0.04f && fwd.sqrMagnitude > 0.01f)
                {
                    float angle = Vector3.SignedAngle(fwd, toOwner, Vector3.up);
                    // Alert: commit to the danger direction (cap
                    // 48). Sitting glance at owner: cap 32, partial.
                    if (Dog.AlertLevel > 0)
                        wantYaw = Mathf.Clamp(angle * 0.85f, -48f, 48f);
                    else
                        wantYaw = Mathf.Clamp(angle * 0.55f, -32f, 32f);
                }
            }
        }
        catch (Exception) { }
        headYaw = Mathf.MoveTowards(headYaw, wantYaw, Time.deltaTime * 55f);
        if (Mathf.Abs(headYaw) > 0.05f)
            neckOrHead.rotation =
                Quaternion.AngleAxis(headYaw * eased, Vector3.up) * neckOrHead.rotation;
    }

    private void SetAnimatorSit(bool sitting)
    {
        try
        {
            if (animator != null && sitParamName != null)
                animator.SetBool(sitParamName, sitting);
        }
        catch (Exception) { }
    }

    private void Discover()
    {
        discovered = true;
        Transform[] all = GetComponentsInChildren<Transform>(true);
        List<string> found = new List<string>();
        for (int i = 0; i < all.Length; i++)
        {
            Transform t = all[i];
            if (t == null) continue;
            string n = t.name.ToLowerInvariant();
            if (hips == null &&
                (n.IndexOf("hip") >= 0 || n.IndexOf("pelvis") >= 0))
            {
                hips = t;
                found.Add("hips=" + t.name);
                continue;
            }
            if (n.IndexOf("spine") >= 0 || n.IndexOf("chest") >= 0 ||
                n.IndexOf("ribcage") >= 0 || n.IndexOf("torso") >= 0)
            {
                spineBones.Add(t);
                found.Add("spine=" + t.name);
                continue;
            }
            if (neckOrHead == null &&
                (n.IndexOf("neck") >= 0 || n.IndexOf("head") >= 0))
            {
                neckOrHead = t;
                found.Add("neck/head=" + t.name);
                continue;
            }
            if (n.IndexOf("ear") >= 0)
            {
                earBones.Add(t);
                found.Add("ear=" + t.name);
                continue;
            }
            if (jawBone == null &&
                (n.IndexOf("jaw") >= 0 || n.IndexOf("mouth") >= 0))
            {
                jawBone = t;
                found.Add("jaw=" + t.name);
                continue;
            }
            bool leg = n.IndexOf("leg") >= 0 || n.IndexOf("arm") >= 0 ||
                       n.IndexOf("thigh") >= 0 || n.IndexOf("shin") >= 0 ||
                       n.IndexOf("calf") >= 0;
            if (!leg) continue;
            bool hind = n.IndexOf("hind") >= 0 || n.IndexOf("back") >= 0 ||
                        n.IndexOf("rear") >= 0 || n.IndexOf("thigh") >= 0;
            bool front = n.IndexOf("front") >= 0 || n.IndexOf("fore") >= 0 ||
                         n.IndexOf("arm") >= 0 || n.IndexOf("shoulder") >= 0;
            bool upper = n.IndexOf("upper") >= 0 || n.IndexOf("thigh") >= 0 ||
                         n.IndexOf("shoulder") >= 0 ||
                         (n.IndexOf("leg") >= 0 && n.IndexOf("lower") < 0 &&
                          n.IndexOf("shin") < 0 && n.IndexOf("calf") < 0);
            if (hind && upper) { hindThighBones.Add(t); found.Add("hindThigh=" + t.name); }
            else if (hind) { hindShinBones.Add(t); found.Add("hindShin=" + t.name); }
            else if (front && upper) { frontLegBones.Add(t); found.Add("frontLeg=" + t.name); }
        }
        // Spine order: root-most first (fewest ancestors last is hard
        // to know; sort by depth so pitch distributes evenly).
        spineBones.Sort(delegate(Transform a, Transform b)
        {
            return Depth(a).CompareTo(Depth(b));
        });

        SkinnedMeshRenderer[] renderers =
            GetComponentsInChildren<SkinnedMeshRenderer>(true);
        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] != null && renderers[i].bounds.size.y > 0.2f)
            {
                bodyHeight = renderers[i].bounds.size.y;
                break;
            }
        }

        Animator[] animators = GetComponentsInChildren<Animator>(true);
        if (animators != null && animators.Length > 0)
        {
            animator = animators[0];
            try
            {
                AnimatorControllerParameter[] pars = animator.parameters;
                // v1.3.0: wolf Animator parameter names are not
                // publicly documented; log them all once so the
                // next version can damp the real speed parameter
                // instead of guessing its name/scale.
                List<string> paramNames = new List<string>();
                for (int i = 0; i < pars.Length; i++)
                {
                    paramNames.Add(pars[i].name + ":" + pars[i].type);
                    string lower = pars[i].name.ToLowerInvariant();
                    if (sitParamName == null &&
                        pars[i].type == AnimatorControllerParameterType.Bool &&
                        lower.IndexOf("sit") >= 0)
                    {
                        sitParamName = pars[i].name;
                    }
                    if (jumpParamName == null &&
                        (lower.IndexOf("jump") >= 0 || lower.IndexOf("leap") >= 0) &&
                        (pars[i].type == AnimatorControllerParameterType.Trigger ||
                         pars[i].type == AnimatorControllerParameterType.Bool))
                    {
                        jumpParamName = pars[i].name;
                        jumpParamIsTrigger =
                            pars[i].type == AnimatorControllerParameterType.Trigger;
                    }
                    if (crouchParamName == null &&
                        pars[i].type == AnimatorControllerParameterType.Bool &&
                        (lower.IndexOf("crouch") >= 0 ||
                         lower.IndexOf("sneak") >= 0 ||
                         lower.IndexOf("prone") >= 0))
                    {
                        crouchParamName = pars[i].name;
                    }
                }
                Log.Out("[K9] animator params: " +
                        (paramNames.Count > 0 ? string.Join(", ", paramNames.ToArray()) : "none"));
            }
            catch (Exception) { }
        }

        Log.Out("[K9] sit pose rig: " +
                (found.Count > 0 ? string.Join(", ", found.ToArray()) : "no bones matched") +
                " bodyHeight=" + bodyHeight.ToString("0.00") +
                " animatorSitParam=" + (sitParamName ?? "none (procedural)") +
                " jumpParam=" + (jumpParamName ?? "none (procedural arc)") +
                " crouchParam=" + (crouchParamName ?? "none (procedural)"));
    }

    private static int Depth(Transform t)
    {
        int d = 0;
        while (t != null && t.parent != null) { d++; t = t.parent; }
        return d;
    }

    private void Pitch(Transform bone, Vector3 rightAxis, float degrees)
    {
        if (bone == null || Mathf.Abs(degrees) < 0.01f) return;
        bone.rotation = Quaternion.AngleAxis(degrees, rightAxis) * bone.rotation;
    }

    private void SetAnimatorCrouch(bool crouching)
    {
        try
        {
            if (animator != null && crouchParamName != null)
                animator.SetBool(crouchParamName, crouching);
        }
        catch (Exception) { }
    }

    /// <summary>v1.4.0 turn lean + acceleration pitch: a running
    /// dog banks into turns and pitches slightly under accel/brake
    /// instead of sliding like a turret. Yaw rate is measured from
    /// the model forward; magnitudes are small and smoothed. Lean
    /// sign is the physically expected bank; field-check visually.</summary>
    private void ApplyLocomotionLean()
    {
        Vector3 fwd = transform.forward;
        fwd.y = 0f;
        if (fwd.sqrMagnitude < 0.01f) return;
        fwd.Normalize();
        float dt = Mathf.Max(Time.deltaTime, 0.001f);
        if (hasLastForward)
        {
            float yawRate = Vector3.SignedAngle(lastForward, fwd, Vector3.up) / dt;
            yawRateSmooth = Mathf.Lerp(yawRateSmooth,
                Mathf.Clamp(yawRate, -220f, 220f), 1f - Mathf.Exp(-dt * 7f));
        }
        lastForward = fwd;
        hasLastForward = true;

        float speed = Dog.ActualSpeed;
        float speedFactor = Mathf.Clamp01((speed - 0.6f) / 2.4f);
        float wantLean = Mathf.Clamp(-yawRateSmooth * 0.055f, -11f, 11f) *
                         speedFactor;
        leanSmooth = Mathf.MoveTowards(leanSmooth, wantLean, dt * 42f);

        float accel = (speed - lastSpeed) / dt;
        lastSpeed = speed;
        float wantPitch = Mathf.Clamp(-accel * 0.9f, -4.5f, 4.5f) *
                          Mathf.Clamp01(speed / 2f);
        accelPitchSmooth = Mathf.MoveTowards(accelPitchSmooth, wantPitch,
                                             dt * 14f);

        if (Mathf.Abs(leanSmooth) < 0.05f &&
            Mathf.Abs(accelPitchSmooth) < 0.05f) return;
        Vector3 right = transform.right;
        right.y = 0f;
        if (right.sqrMagnitude > 0.01f) right.Normalize();
        if (hips != null)
        {
            hips.rotation = Quaternion.AngleAxis(leanSmooth * 0.65f, fwd) *
                            hips.rotation;
            Pitch(hips, right, accelPitchSmooth * 0.6f);
        }
        for (int i = 0; i < spineBones.Count; i++)
        {
            spineBones[i].rotation =
                Quaternion.AngleAxis(leanSmooth * 0.35f / spineBones.Count, fwd) *
                spineBones[i].rotation;
            Pitch(spineBones[i], right,
                  accelPitchSmooth * 0.4f / spineBones.Count);
        }
    }

    /// <summary>v1.4.0 crouch/prone low posture: body pressed down,
    /// spine level-low, head forward with eyes up, legs folded a
    /// little. Used for stealth follow and guard alert. Modest
    /// amounts so feet stay planted and nothing clips badly.</summary>
    private void ApplyCrouchPose(float b)
    {
        Vector3 right = transform.right;
        right.y = 0f;
        if (right.sqrMagnitude < 0.01f) right = Vector3.right;
        right.Normalize();
        if (hips != null)
        {
            hips.position += Vector3.down * (bodyHeight * 0.16f * b);
            Pitch(hips, right, 7f * b);
        }
        if (spineBones.Count > 0)
        {
            float per = 9f * b / spineBones.Count;
            for (int i = 0; i < spineBones.Count; i++)
                Pitch(spineBones[i], right, per);
        }
        // Head low but eyes up, scanning (alert shepherd crouch).
        Pitch(neckOrHead, right, -13f * b);
        for (int i = 0; i < frontLegBones.Count; i++)
            Pitch(frontLegBones[i], right, -16f * b);
        for (int i = 0; i < hindThighBones.Count; i++)
            Pitch(hindThighBones[i], right, 24f * b);
        for (int i = 0; i < hindShinBones.Count; i++)
            Pitch(hindShinBones[i], right, -18f * b);
    }

    /// <summary>v1.4.0 obstacle-jump arc: fire the rig's jump
    /// trigger when it has one; always add a small procedural arc
    /// (hips lift + pitch nose-up then down) so the hop reads as a
    /// jump even on the plain wolf rig.</summary>
    private void ApplyJumpArc()
    {
        float pulse = Dog.JumpPulseTime;
        if (pulse <= 0f) return;
        if (pulse != lastJumpPulseHandled)
        {
            lastJumpPulseHandled = pulse;
            try
            {
                if (animator != null && jumpParamName != null)
                {
                    if (jumpParamIsTrigger) animator.SetTrigger(jumpParamName);
                    else animator.SetBool(jumpParamName, true);
                }
            }
            catch (Exception) { }
        }
        float t = (Time.time - pulse) / 0.5f;
        if (t < 0f || t > 1f)
        {
            try
            {
                if (animator != null && jumpParamName != null &&
                    !jumpParamIsTrigger)
                    animator.SetBool(jumpParamName, false);
            }
            catch (Exception) { }
            return;
        }
        if (hips == null) return;
        Vector3 right = transform.right;
        right.y = 0f;
        if (right.sqrMagnitude > 0.01f) right.Normalize();
        float arc = Mathf.Sin(t * 3.14159f);
        hips.position += Vector3.up * (bodyHeight * 0.14f * arc);
        Pitch(hips, right, Mathf.Lerp(-9f, 8f, t) * arc);
        Pitch(neckOrHead, right, Mathf.Lerp(6f, -5f, t) * arc);
    }

    /// <summary>v1.4.0 detail micro-actions, kept subtle and
    /// combat-companion in tone (no pet tricks):
    ///  - ears erect toward danger while alert (ear bones if the
    ///    rig has them, else head pitch-up)
    ///  - panting after exertion: jaw oscillation + head bob
    ///  - head shake at rest every ~25-50s (0.55s decaying)
    ///  - slow breathing while sitting/crouched</summary>
    private void ApplyMicroActions(float sitEased, float crouchEased)
    {
        float now = Time.time;
        Vector3 right = transform.right;
        right.y = 0f;
        if (right.sqrMagnitude < 0.01f) right = Vector3.right;
        right.Normalize();

        // Ears up on alert.
        if (alertBlend > 0.01f)
        {
            if (earBones.Count > 0)
            {
                for (int i = 0; i < earBones.Count; i++)
                    Pitch(earBones[i], right, -14f * alertBlend);
            }
            else
            {
                Pitch(neckOrHead, right, -5f * alertBlend);
            }
        }

        // Panting after running/fighting.
        if (Dog.ActualSpeed > 2.6f || Dog.GetAttackTarget() != null)
            pantUntil = now + 6f;
        if (now < pantUntil && Dog.ActualSpeed < 1.2f)
        {
            float pant = Mathf.Sin(now * 18.85f); // ~3 Hz
            if (jawBone != null)
                Pitch(jawBone, right, 7f + 6f * pant);
            Pitch(neckOrHead, right, 1.6f * pant);
        }

        // Head shake at rest (not on alert, not while moving).
        if (now >= nextShakeTime)
        {
            nextShakeTime = now + UnityEngine.Random.Range(25f, 50f);
            if (Dog.ActualSpeed < 0.3f && Dog.AlertLevel == 0)
                shakeStartTime = now;
        }
        float shakeT = (now - shakeStartTime) / 0.55f;
        if (shakeT >= 0f && shakeT < 1f && neckOrHead != null)
        {
            float decay = 1f - shakeT;
            float yaw = Mathf.Sin(shakeT * 25.13f) * 13f * decay;
            neckOrHead.rotation =
                Quaternion.AngleAxis(yaw, Vector3.up) * neckOrHead.rotation;
        }

        // Breathing while settled in sit/crouch.
        float settled = Mathf.Max(sitEased, crouchEased);
        if (settled > 0.3f && hips != null)
        {
            float breath = Mathf.Sin(now * 1.57f); // ~0.25 Hz
            hips.position += Vector3.up * (0.008f * breath * settled);
            Pitch(neckOrHead, right, 0.8f * breath * settled);
        }
    }

    private void ApplyPose(float b)
    {
        Vector3 right = transform.right;
        right.y = 0f;
        if (right.sqrMagnitude < 0.01f) right = Vector3.right;
        right.Normalize();
        Vector3 forward = transform.forward;
        forward.y = 0f;
        if (forward.sqrMagnitude < 0.01f) forward = Vector3.forward;
        forward.Normalize();

        // Negative pitch around the right axis tilts the spine UP
        // (sitting dog: chest up, front legs vertical, head alert).
        if (hips != null)
        {
            hips.position += Vector3.down * (bodyHeight * 0.20f * b)
                             - forward * (bodyHeight * 0.10f * b);
            Pitch(hips, right, -14f * b);
        }
        if (spineBones.Count > 0)
        {
            float per = -26f * b / spineBones.Count;
            for (int i = 0; i < spineBones.Count; i++)
                Pitch(spineBones[i], right, per);
        }
        // Head stays level and looking out, ears up (reference pose).
        Pitch(neckOrHead, right, 24f * b);
        // Front legs stay vertical under the raised chest.
        for (int i = 0; i < frontLegBones.Count; i++)
            Pitch(frontLegBones[i], right, 30f * b);
        // Hindquarters fold under.
        for (int i = 0; i < hindThighBones.Count; i++)
            Pitch(hindThighBones[i], right, 55f * b);
        for (int i = 0; i < hindShinBones.Count; i++)
            Pitch(hindShinBones[i], right, -45f * b);
    }
}
