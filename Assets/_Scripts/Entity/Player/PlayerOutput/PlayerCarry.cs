using UnityEngine;

// One link per pair. The standing player owns the interaction, the passenger owns recovery.
internal sealed class PlayerCarry
{
    private const float LiftDuration = 2f;
    private const float SignalTimeout = 0.6f;
    private readonly PlayerBrain owner;
    private readonly RaycastHit[] aimHits = new RaycastHit[48];
    private readonly System.Collections.Generic.List<(Collider passenger, Collider carrier)> ignored = new();
    private PlayerBrain passenger;
    private PlayerCarry carrier;
    private Transform shoulder;
    private GameObject poseRoot;
    private Transform hipPoseTarget;
    private Transform spinePoseTarget;
    private Rigidbody pelvis;
    private Rigidbody spine;
    private Pose initialPelvis;
    private Pose initialSpine;
    private float started;
    private float lastSignal;
    private float releaseUntil;
    private bool holding;
    private Vector3 safePosition;

    internal bool Active => passenger != null;
    internal bool Lifting => Active && !holding;
    internal bool Attached => carrier != null;
    internal bool Released { get; private set; }
    internal Quaternion Facing { get; private set; }

    internal PlayerCarry(PlayerBrain owner)
    {
        this.owner = owner;
    }

    internal PlayerBrain AimTarget()
    {
        if (Active || Attached || owner.PlayerCam == null || owner.Interact.IsHolding ||
            owner.Input.IsInputBlocked || owner.Input.IsMovementBlocked ||
            owner.ActionController.IsRagdollActive || owner.ActionController.Movement.IsForcedMovementActive ||
            !owner.ActionController.IsGroundedNow || owner.Rocket != null && owner.Rocket.IsFlying)
            return null;

        Ray ray = owner.PlayerCam.ViewportPointToRay(new Vector3(0.5f, 0.5f));
        float distance = Vector3.Distance(owner.transform.position, ray.origin) + owner.InteractDistance;
        RaycastHit nearest = default;
        int count = Physics.RaycastNonAlloc(ray, aimHits, distance, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        if (count == aimHits.Length) return null;
        for (int i = 0; i < count; i++)
        {
            var hit = aimHits[i];
            if (hit.transform.IsChildOf(owner.transform) || hit.distance >= distance) continue;
            nearest = hit;
            distance = hit.distance;
        }
        if (nearest.collider == null) return null;
        var target = nearest.collider.GetComponentInParent<PlayerBrain>();
        if (!Available(target) || Vector3.Distance(owner.transform.position, nearest.point) > owner.InteractDistance ||
            Physics.Linecast(owner.transform.position + Vector3.up, nearest.point,
                Physics.DefaultRaycastLayers & ~LayerMask.GetMask("Ragdoll"), QueryTriggerInteraction.Ignore))
            return null;
        return target;
    }

    private bool Available(PlayerBrain target)
    {
        return target != null && target != owner && target.isActiveAndEnabled &&
            target.ActionController.IsRagdollActive && !target.ActionController.IsRagdollLaunchPending &&
            !target.Carry.Attached && !target.Carry.Active;
    }

    internal bool Handle(PlayerInteraction input)
    {
        if (owner.StateResolver is not LocalPlayerStateResolver) return false;
        if (Active)
        {
            if (holding && input == PlayerInteraction.DefaultPrimary && TryFindSpace(out var point))
            {
                Release(point);
                releaseUntil = Time.time + 0.2f;
                SendNow();
            }
            return true;
        }
        if (input != PlayerInteraction.DefaultPrimary) return false;
        var target = AimTarget();
        if (target == null) return false;
        if (Begin(target)) SendNow();
        return true;
    }

    private void SendNow()
    {
        if (owner.StateResolver is LocalPlayerStateResolver local) local.SendCarrySnapshot();
    }

    // The server clears snapshot interactions after broadcasting. Repeat while linked.
    internal PlayerInteraction Signal
    {
        get
        {
            if (Lifting) return PlayerInteraction.SpecialInteract;
            if (Active) return PlayerInteraction.KeyInteract;
            return Time.time < releaseUntil ? PlayerInteraction.Secondary : PlayerInteraction.None;
        }
    }

    internal void Receive(PlayerCombinedState state)
    {
        if (state.PhysicalMode != PlayerPhysicalMode.Default || state.HeldEntityCategory != EntityCategory.Player)
        {
            if (Active) ReleaseAtSide();
            return;
        }
        if (state.Interaction == PlayerInteraction.Secondary)
        {
            if (Active) ReleaseAtSide();
            return;
        }
        if (state.Interaction != PlayerInteraction.SpecialInteract && state.Interaction != PlayerInteraction.KeyInteract) return;
        lastSignal = Time.time;
        if (!Active)
        {
            if (owner.ActionController.IsRagdollActive || PlayerSpawnManager.Instance == null) return;
            foreach (var target in PlayerSpawnManager.Instance.Players)
            {
                if (!Available(target) || target.StateResolver is not LocalPlayerStateResolver) continue;
                if (Vector3.Distance(owner.transform.position, target.PhysicsPos) > owner.InteractDistance + 2f) return;
                Begin(target);
                break;
            }
        }
        if (Lifting && state.Interaction == PlayerInteraction.KeyInteract) Hold();
    }

    private bool Begin(PlayerBrain target)
    {
        if (owner.CarryPassengerClip == null) return false;
        shoulder = owner.Animator.GetBoneTransform(HumanBodyBones.LeftShoulder);
        pelvis = target.BodyParts.Find(part => part != null && part.Type == BodyPartType.Pelvis)?.Rb;
        spine = target.BodyParts.Find(part => part != null && part.Type == BodyPartType.Spine)?.Rb;
        if (shoulder == null || pelvis == null || spine == null || !owner.Animator.isActiveAndEnabled) return false;

        poseRoot = new GameObject("Carry Passenger Pose") { hideFlags = HideFlags.HideAndDontSave };
        poseRoot.transform.SetParent(shoulder, false);
        hipPoseTarget = new GameObject("Hips").transform;
        hipPoseTarget.SetParent(poseRoot.transform, false);
        spinePoseTarget = new GameObject("Spine").transform;
        spinePoseTarget.SetParent(poseRoot.transform, false);
        passenger = target;
        passenger.Carry.carrier = this;
        passenger.Carry.Released = false;
        safePosition = target.PhysicsPos;
        started = Time.time;
        holding = false;
        releaseUntil = 0;
        Facing = owner.Animator.transform.rotation;
        initialPelvis = new Pose(pelvis.position, pelvis.rotation);
        initialSpine = new Pose(spine.position, spine.rotation);
        owner.Interact.CancelPendingAttackImpact();
        owner.ActionController.Movement.Stop();
        owner.Animator.Play("UpperBody Layer.Empty", 1, 0);
        owner.Animator.Play("Base Layer.Scene", 0, 0);
        SetAttached(true);
        return true;
    }

    private void SetAttached(bool attached)
    {
        if (!attached)
        {
            foreach (var pair in ignored)
                if (pair.passenger != null && pair.carrier != null)
                    Physics.IgnoreCollision(pair.passenger, pair.carrier, false);
            ignored.Clear();
        }
        foreach (var part in passenger.BodyParts)
        {
            if (part == null || part.Rb == null) continue;
            if (attached && part.Col != null)
            {
                Ignore(part.Col, owner.Col);
                foreach (var other in owner.BodyParts)
                    if (other != null) Ignore(part.Col, other.Col);
            }
            if (part.Rb != pelvis && part.Rb != spine) continue;
            var body = part.Rb;
            body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
            body.isKinematic = attached;
            body.useGravity = !attached;
            if (!attached) body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
        }
    }

    private void Ignore(Collider first, Collider second)
    {
        if (second == null || Physics.GetIgnoreCollision(first, second) ||
            Physics.GetIgnoreLayerCollision(first.gameObject.layer, second.gameObject.layer)) return;
        Physics.IgnoreCollision(first, second);
        ignored.Add((first, second));
    }

    internal void Tick()
    {
        if (!Active) return;
        if (!passenger.ActionController.IsRagdollActive || owner.ActionController.IsRagdollActive ||
            owner.Interact.IsHolding || !passenger.isActiveAndEnabled ||
            owner.StateResolver is RemotePlayerStateResolver && Time.time - lastSignal > SignalTimeout)
        {
            ReleaseAtSide();
            return;
        }
        if (!holding && Time.time - started >= LiftDuration)
        {
            Hold();
            SendNow();
        }
    }

    private void Hold()
    {
        holding = true;
        owner.Animator.Play("Base Layer.Idle", 0, 0f);
        owner.Animator.Play("UpperBody Layer.Carry Hold", 1, 1f);
    }

    internal void FixedTick()
    {
        if (!Active || !passenger.ActionController.IsRagdollActive) return;
        float progress = holding ? 1f : Mathf.Clamp01((Time.time - started) / LiftDuration);
        owner.CarryPassengerClip.SampleAnimation(poseRoot, progress * owner.CarryPassengerClip.length);
        // Apply the shoulder's rotation without scaling the passenger offsets.
        Pose hipPose = new(shoulder.position + shoulder.rotation * hipPoseTarget.localPosition,
            shoulder.rotation * hipPoseTarget.localRotation);
        Pose spinePose = new(shoulder.position + shoulder.rotation * spinePoseTarget.localPosition,
            shoulder.rotation * spinePoseTarget.localRotation);
        float blend = Mathf.SmoothStep(0, 1, Mathf.InverseLerp(0.08f, 0.42f, progress));
        Follow(pelvis, initialPelvis, hipPose, blend);
        Follow(spine, initialSpine, spinePose, blend);
    }

    private static void Follow(Rigidbody body, Pose start, Pose end, float blend)
    {
        body.MovePosition(Vector3.Lerp(start.position, end.position, blend));
        body.MoveRotation(Quaternion.Slerp(start.rotation, end.rotation, blend));
    }

    private bool TryFindSpace(out Vector3 point)
    {
        Vector3 origin = owner.transform.position;
        for (float radius = 1f; radius <= 3f; radius += 0.5f)
        {
            for (int i = 0; i < 12; i++)
            {
                Vector3 offset = Quaternion.AngleAxis(i * 30f, Vector3.up) * owner.Animator.transform.right * radius;
                Vector3 top = origin + Vector3.up;
                if (Physics.Raycast(top, offset.normalized, radius, Physics.DefaultRaycastLayers &
                    ~LayerMask.GetMask("Ragdoll"), QueryTriggerInteraction.Ignore)) continue;
                if (!Physics.Raycast(top + offset, Vector3.down, out var hit, 2f,
                    owner.GroundLayerMask, QueryTriggerInteraction.Ignore) || hit.normal.y < 0.7f) continue;
                point = hit.point;
                if (!Physics.CheckCapsule(point + Vector3.up * 0.47f, point + Vector3.up * 1.4f,
                    0.43f, Physics.DefaultRaycastLayers & ~LayerMask.GetMask("Ragdoll"), QueryTriggerInteraction.Ignore))
                    return true;
            }
        }
        point = safePosition;
        return false;
    }

    private void ReleaseAtSide()
    {
        TryFindSpace(out var point);
        Release(point);
    }

    internal void Disconnect()
    {
        carrier?.ReleaseAtSide();
        if (Active) ReleaseAtSide();
        Released = false;
        releaseUntil = 0;
    }

    internal void Recover()
    {
        carrier?.ReleaseAtSide();
        Released = false;
    }

    private void Release(Vector3 point)
    {
        if (!Active) return;
        var target = passenger;
        if (target.ActionController.IsRagdollActive)
        {
            SetAttached(false);
            Vector3 delta = point + Vector3.up * 0.4f - pelvis.position;
            foreach (var part in target.BodyParts)
            {
                if (part == null || part.Rb == null) continue;
                part.Rb.position += delta;
                if (part.Rb.isKinematic) continue;
                part.Rb.linearVelocity = Vector3.zero;
                part.Rb.angularVelocity = Vector3.zero;
            }
            target.Carry.Released = true;
        }
        target.Carry.carrier = null;
        passenger = null;
        if (poseRoot != null)
        {
            if (Application.isPlaying) Object.Destroy(poseRoot);
            else Object.DestroyImmediate(poseRoot);
        }
        poseRoot = null;
        if (owner.Animator.isActiveAndEnabled && !owner.ActionController.IsRagdollActive)
        {
            if (!holding) owner.Animator.Play("Base Layer.Idle", 0, 0f);
            owner.Animator.Play("UpperBody Layer.Empty", 1, 0f);
        }
        holding = false;
    }
}
