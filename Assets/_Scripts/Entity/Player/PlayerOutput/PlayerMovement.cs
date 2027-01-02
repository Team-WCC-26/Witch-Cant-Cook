using UnityEngine;

public class PlayerMovement
{
    private readonly PlayerBrain brain;



    #region Movement Settings
    private readonly float moveSpeed;
    private readonly float runMultiplier;
    private readonly float jumpPower;

    //baseFrictionAccel 여기에 먹힘 : 가속도와 감속도
    private readonly float acceleration;
    private readonly float deceleration;
    #endregion

    private Rigidbody rb => brain.Rb;
    private bool CanApplyPhysics => rb != null && !rb.isKinematic;

    private float forcedMovementUntil;
    private bool stopAfterForcedMovement;
    private float ejectionStartedAt;
    private float dampingBeforeEjection;
    private float ejectionMaxDuration = 5f;
    public bool IsEjectionActive { get; private set; }
    public bool IsForcedMovementActive => IsEjectionActive || Time.time < forcedMovementUntil;

    /// <summary>Applies movement from an ingredient impact.</summary>
    public void ApplyIngredientKnockback(Vector3 incomingVelocity)
    {
        ApplyHitKnockback(incomingVelocity, brain.KnockbackSpeed, null);
    }

    internal void ApplyHitKnockback(Vector3 incomingVelocity, float baseSpeed, RoleSelectionUI.RoleCard attackerRole)
    {
        baseSpeed *= brain.SelectedRole?.incomingKnockbackMultiplier ?? 1f;
        baseSpeed *= attackerRole?.outgoingKnockbackMultiplier ?? 1f;
        if (!CanApplyPhysics || brain.StateResolver is not LocalPlayerStateResolver ||
            brain.StateResolver.CurrentState.PhysicalMode != PlayerPhysicalMode.Default ||
            brain.ActionController.IsRagdollActive || brain.Rocket.IsFlying ||
            IsForcedMovementActive || brain.Health == null || brain.Health.CurHealth <= 0f ||
            brain.Health.IsDmgBlocked || baseSpeed <= 0f) return;

        Vector3 transferredVelocity = Vector3.ProjectOnPlane(incomingVelocity, Vector3.up);
        if (transferredVelocity.sqrMagnitude <= 0.0001f) return;

        BeginForcedMovement(brain.KnockbackDuration, true);
        transferredVelocity = transferredVelocity.normalized * baseSpeed;
        Vector3 horizontalVelocity = Vector3.ProjectOnPlane(rb.linearVelocity, Vector3.up);
        rb.AddForce(transferredVelocity - horizontalVelocity, ForceMode.VelocityChange);
    }

    public void BeginEjectionMovement(float maxDuration = 5f)
    {
        if (!IsEjectionActive)
            dampingBeforeEjection = rb.linearDamping;

        stopAfterForcedMovement = false;
        IsEjectionActive = true;
        ejectionStartedAt = Time.time;
        ejectionMaxDuration = Mathf.Max(0.1f, maxDuration);
        rb.linearDamping = dampingBeforeEjection * 0.5f;
    }

    public void UpdateEjectionMovement(bool canContinue)
    {
        if (!IsEjectionActive) return;

        float elapsed = Time.time - ejectionStartedAt;
        // Allow the launch impulse to take effect before checking for landing.
        bool landed = elapsed >= 0.1f && rb.linearVelocity.y <= 0f && IsGrounded();
        if (canContinue && !landed && elapsed < ejectionMaxDuration) return;

        rb.linearDamping = dampingBeforeEjection;
        IsEjectionActive = false;
    }

    public void BeginForcedMovement(float duration, bool stopOnEnd = false)
    {
        forcedMovementUntil = Time.time + Mathf.Max(0f, duration);
        stopAfterForcedMovement = stopOnEnd;
    }

    public void UpdateForcedMovement(bool canContinue)
    {
        if (!stopAfterForcedMovement) return;
        if (!canContinue || !CanApplyPhysics)
        {
            stopAfterForcedMovement = false;
            return;
        }
        if (IsForcedMovementActive) return;

        stopAfterForcedMovement = false;
        Stop();
    }

    public void UpdateForcedMovementSpeed()
    {
        CurrentSpeed = new Vector3(rb.linearVelocity.x, 0f, rb.linearVelocity.z).magnitude;
    }

    public float CurrentSpeed { get; private set; }
    public bool IsGroundedNow => IsGrounded();
    public float VerticalSpeed => rb.linearVelocity.y;
    public float SpeedMultiplier { get; set; } = 1f;

    /// <summary>
    /// 목표 속도로 수렴하는 빠르기를 조절하는 마찰 계수.
    /// 1(기본값)이면 사실상 즉시 목표 속도에 도달하고(기존 동작과 동일),
    /// 값이 낮을수록 관성이 남아 서서히 수렴한다(빙판 등에서 미끄러지는 느낌).
    /// </summary>
    public float FrictionMultiplier { get; set; } = 1f;

    private float lastGroundedTime = float.NegativeInfinity;
    private float bedBounceJumpBlockedUntil;
    public bool CanJump => CanApplyPhysics &&
        Time.time >= bedBounceJumpBlockedUntil &&
        !IsOnBed() &&
        (IsGroundedNow || Time.time - lastGroundedTime <= brain.CoyoteTime);

    public PlayerMovement(PlayerBrain brain, float moveSpeed, float runMultiplier, float jumpPower, float acceleration, float deceleration)
    {
        this.brain = brain;
        this.moveSpeed = moveSpeed;
        this.runMultiplier = runMultiplier;
        this.jumpPower = jumpPower;
        this.acceleration = acceleration;
        this.deceleration = deceleration;
    }

    public void Move(Vector2 moveInput, bool isRun)
    {
        if (brain.Carry.Lifting)
        {
            Stop();
            return;
        }

        Quaternion moveRotation =
            brain.CameraController != null
            && brain.CameraController.isActiveAndEnabled
                ? brain.CameraController.YawRotation
                : brain.transform.rotation;

        Vector3 moveDir =
            moveRotation * Vector3.right * moveInput.x +
            moveRotation * Vector3.forward * moveInput.y;

        if (moveDir.sqrMagnitude > 1f)
        {
            moveDir.Normalize();
        }

        float speed = (isRun ? moveSpeed * runMultiplier : moveSpeed) * SpeedMultiplier * (brain.SelectedRole?.moveMultiplier ?? 1f);
        Vector3 targetVelocity = moveDir * speed;

        // 목표 속도가 현재보다 커지는 "가속" 상황은 항상 즉각 반응하게 두고(입력이 먹통처럼 느껴지지 않게),
        // 목표 속도가 현재보다 작아지는 "감속/정지" 상황에서만 FrictionMultiplier를 적용해
        // 관성이 남아 미끄러지는 느낌을 낸다. (빙판: 밀 때는 평소처럼, 멈추거나 방향을 바꿀 때만 미끄러짐)
        bool hasMoveInput = moveDir.sqrMagnitude > 0.0001f;
        float targetSpeed = hasMoveInput ? targetVelocity.magnitude : 0f;
        float currentSpeed = CurrentSpeed;
        float velocityDelta = targetSpeed > currentSpeed ? acceleration : deceleration * FrictionMultiplier;
        float newSpeed = Mathf.MoveTowards(currentSpeed, targetSpeed, velocityDelta * Time.fixedDeltaTime);
        CurrentSpeed = newSpeed;

        // Remote animation uses movement speed without driving the kinematic body.
        if (!CanApplyPhysics) return;

        Vector3 currentHorizontal = new Vector3(rb.linearVelocity.x, 0f, rb.linearVelocity.z);
        Vector3 velocityDirection = hasMoveInput ? moveDir.normalized : currentHorizontal.normalized;
        Vector3 newHorizontal = velocityDirection * newSpeed;
        rb.linearVelocity = new Vector3(
            newHorizontal.x,
            rb.linearVelocity.y,
            newHorizontal.z
        );
        rb.angularVelocity = Vector3.zero;
    }

    public void Stop()
    {
        CurrentSpeed = 0f;
        if (!CanApplyPhysics) return;
        rb.linearVelocity = new Vector3(
            0f,
            rb.linearVelocity.y,
            0f
        );
        rb.angularVelocity = Vector3.zero;

        CurrentSpeed = 0f;
    }

    #region Jump
    public void TryBounceOnBed(Collision collision)
    {
        if (Time.time < bedBounceJumpBlockedUntil || !IsBed(collision.collider)) return;

        for (int contactIndex = 0; contactIndex < collision.contactCount; contactIndex++)
        {
            ContactPoint contact = collision.GetContact(contactIndex);
            if (contact.normal.y < 0.5f) continue;

            // Replace the material rebound with a stable launch speed.
            Vector3 velocity = rb.linearVelocity;
            velocity.y = brain.BedBounceSpeed;
            rb.linearVelocity = velocity;
            lastGroundedTime = float.NegativeInfinity;
            bedBounceJumpBlockedUntil = Time.time + Mathf.Max(0.1f, brain.CoyoteTime);
            SoundManager.GetOrCreate().Play(SoundId.BedBounce, contact.point);
            return;
        }
    }

    public void Jump()
    {
        if (!CanJump) return;

        Vector3 velocity = rb.linearVelocity;
        velocity.y = 0f;
        rb.linearVelocity = velocity;

        rb.AddForce(Vector3.up * jumpPower, ForceMode.Impulse);
    }

    public void ApplyFallGravity()
    {
        if (!CanApplyPhysics || rb.linearVelocity.y >= 0f) return;

        rb.AddForce(
            Physics.gravity * (brain.FallMultiplier - 1f),
            ForceMode.Acceleration
        );
    }

    private bool IsOnBed()
    {
        return TryGetGround(out RaycastHit hit) && IsBed(hit.collider);
    }

    private static bool IsBed(Collider surface)
    {
        return surface != null && surface.sharedMaterial != null &&
            surface.sharedMaterial.name == "BedBounce";
    }

    private bool IsGrounded()
    {
        return TryGetGround(out _);
    }

    private bool TryGetGround(out RaycastHit hit)
    {
        hit = default;
        if (brain.Col == null) return false;

        Bounds bounds = brain.Col.bounds;
        float radius = Mathf.Min(bounds.extents.x, bounds.extents.z) * 0.9f;
        float distance = bounds.extents.y - radius + brain.GroundCheckDistance;

        if (brain.DebugGroundCheck)
        {
            Debug.DrawRay(
                bounds.center,
                Vector3.down * (distance + radius),
                Color.green
            );
        }

        return Physics.SphereCast(
            bounds.center,
            radius,
            Vector3.down,
            out hit,
            distance,
            brain.GroundLayerMask,
            QueryTriggerInteraction.Ignore
        );
    }

    public void UpdateGroundState()
    {
        if (IsGrounded())
            lastGroundedTime = Time.time;
    }
    #endregion
}