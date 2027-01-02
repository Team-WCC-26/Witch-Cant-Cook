using System.Collections.Generic;
using Unity.Cinemachine;
using UnityEngine;

[DisallowMultipleComponent]
public sealed class PlayerBrain : MonoBehaviour
{
    #region Inspector References

    [field: Header("Core")]
    [field: SerializeField] public Collider Col { get; private set; } = null;
    [field: SerializeField] public Rigidbody Rb { get; private set; } = null;

    [field: Header("Systems")]
    [field: SerializeField] public PlayerInputHandler Input { get; private set; } = null;
    [field: SerializeField] public PlayerCameraController CameraController { get; private set; } = null;
    [field: SerializeField] public PlayerEffectController EffectController { get; private set; } = null;
    [field: SerializeField] public PlayerGlow Glow { get; private set; } = null;

    [field: Header("Animated Body")]
    [field: SerializeField] public Transform FacingRoot { get; private set; }
    [field: SerializeField] public Animator Animator { get; private set; } = null;

    [field: Header("Camera Settings")]
    [field: SerializeField] public Transform CameraFollowTarget { get; private set; } = null;
    [field: SerializeField] public Transform CameraLookAtTarget { get; private set; } = null;

    [field: Header("Attachment Points")]
    [field: SerializeField] public Transform ItemPoint { get; private set; } = null;
    [field: SerializeField] public Transform EquipPoint { get; private set; } = null;
    [field: SerializeField] public GameObject ThrowPoint { get; private set; } = null;

    [field: Header("Ragdoll")]
    [field: SerializeField] public List<BodyPart> BodyParts { get; private set; } = new();

    #endregion

    #region Inspector Settings

    [field: Header("Network")]
    [field: SerializeField] public string PlayerId { get; set; } = null;
    internal ushort RoleBodySlot { get; set; }
    internal RoleSelectionUI.RoleCard SelectedRole => RoleSelectionUI.FindRole(RoleBodySlot);

    [field: Header("Base Move")]
    [field: SerializeField] public float MoveSpeed { get; private set; }
    [field: SerializeField] public float RunMultiplier { get; private set; }
    [field: SerializeField, Min(0f)] public float Acceleration { get; private set; }
    [field: SerializeField, Min(0f)] public float Deceleration { get; private set; }

    [field: Header("Ingredient Knockback")]
    [field: SerializeField, Min(0f)] public float KnockbackSpeed { get; private set; } = 8f;
    [field: SerializeField, Min(0f)] public float KnockbackDuration { get; private set; } = 0.12f;

    [field: Header("Jump")]
    [field: SerializeField] public LayerMask GroundLayerMask { get; private set; } = ~0;
    [field: SerializeField] public float JumpPower { get; private set; } = 5.5f;
    [field: SerializeField, Min(0.1f)] public float BedBounceSpeed { get; private set; } = 7f;
    [field: SerializeField] public SoundSO BedBounceSound { get; private set; }
    [field: SerializeField, Min(1f)] public float FallMultiplier { get; private set; } = 2.5f;
    [field: SerializeField, Min(0f)] public float CoyoteTime { get; private set; } = 0.1f;
    [field: SerializeField, Min(0f)] public float JumpRepeatDelay { get; private set; } = 0.2f;

    [field: Header("Jump Validation")]
    [field: SerializeField] public float GroundCheckDistance { get; private set; } = 0.08f;
    [field: SerializeField, Min(0f)] public float FallCheckDistance { get; private set; } = 0.3f;
    [field: SerializeField] public bool DebugGroundCheck { get; private set; } = false;

    [field: Header("Action")]
    [field: SerializeField, Min(0f), InspectorName("주먹 피해량")] public float PunchDamage { get; private set; } = 10f;
    [field: SerializeField, Min(0f)] public float RecoveryDelay { get; private set; } = 0.1f;

    [field: Header("Interaction")]
    [field: SerializeField] public PhysicsCastProbe[] InteractionCasts { get; private set; } = System.Array.Empty<PhysicsCastProbe>();
    [field: SerializeField] public PhysicsCastProbe CameraInteractionCast { get; private set; }
    [field: SerializeField, HideInInspector] public LayerMask InteractLayerMask { get; private set; } = (1 << 7) | (1 << 10);
    [field: SerializeField, HideInInspector] public Vector3 InteractRayStartOffset { get; private set; } = new(0f, 0f, 0.3f);
    [field: SerializeField, HideInInspector, Min(0.01f)] public float InteractDistance { get; private set; } = 3.0f;
    [field: SerializeField, HideInInspector] public float InteractRadius { get; private set; } = 0.35f;
    [field: SerializeField, HideInInspector] public bool DebugInteraction { get; private set; } = false;

    [field: Header("Throw")]
    [field: SerializeField] public float ThrowForce { get; private set; } = 8.0f;
    [field: SerializeField, Tooltip("위아래 투척 각도(도). 양수는 위쪽, 음수는 아래쪽입니다.")]
    public float ThrowAngle { get; private set; } = 0.0f;
    [field: SerializeField, Range(-180f, 180f), Tooltip("좌우 투척 각도(도). 양수는 오른쪽, 음수는 왼쪽입니다. 0이면 기존 방향을 유지합니다.")]
    public float ThrowYawAngle { get; private set; } = 0.0f;
    [field: SerializeField, Min(0.1f)] public float ThrowMaxDistance { get; private set; } = 15f;
    [field: SerializeField] public Material ThrowTrajectoryMaterial { get; private set; }

    [field: Header("Downward Throw Compensation")]
    [field: SerializeField, Tooltip("아래를 볼수록 기본 상승 보정 각도를 줄입니다.")]
    public bool UseDownwardThrowCompensation { get; private set; } = true;
    [field: SerializeField, Range(0f, 89f), Tooltip("하향 보정을 시작하는 시선 각도(도). 0은 수평입니다.")]
    public float DownwardThrowStartAngle { get; private set; } = 0f;
    [field: SerializeField, Range(0f, 89f), Tooltip("하향 보정이 완전히 적용되는 시선 각도(도). 시작 각도보다 크게 설정하세요.")]
    public float DownwardThrowFullAngle { get; private set; } = 45f;
    [field: SerializeField, Range(-90f, 90f), Tooltip("보정 완료 시 시선에 더할 각도(도). 0은 시선 방향, 음수는 더 가파른 아래 방향입니다.")]
    public float DownwardThrowFinalAngle { get; private set; } = 0f;

    [field: Header("Health")]
    [field: SerializeField, Min(0f)] public float MaxHealth { get; private set; } = 100f;
    [field: SerializeField, Min(0f)] public float DamageCooldown { get; private set; } = 0.2f;
    [field: SerializeField, Min(0f)] public float RagdollStunDuration { get; private set; } = 10f;

    #endregion

    #region Runtime State

    private PlayerActionController actionController = null;
    private PlayerInteract interact;
    private PlayerStateResolver stateResolver = null;

    private Camera playerCamera = null;
    private CinemachineCamera virtualCamera = null;
    private bool isInitialized = false;
    private PlayerRocketController rocket;
    private PlayerFocusHighlight focusHighlight;

    #endregion

    #region Properties
    public PlayerActionController ActionController => actionController;
    public PlayerBodyContext Body { get; private set; }
    public Vector3 PhysicsPos => Body != null ? Body.PhysicsPos
        : Rb != null ? Rb.position : transform.position;
    public Vector3 VisualPos => Body != null ? Body.VisualPos : transform.position;
    public PlayerInteract Interact => interact;
    internal PlayerCarry Carry { get; private set; }
    [field: SerializeField] internal AnimationClip CarryPassengerClip { get; private set; }
    public PlayerThrowTracker ThrowTrajectory { get; private set; }
    public PlayerStateResolver StateResolver => stateResolver;
    public Camera PlayerCam => playerCamera;
    public PlayerHealthData Health { get; private set; }
    public PlayerRocketController Rocket
    {
        get
        {
            if (rocket == null)
            {
                rocket = GetComponent<PlayerRocketController>();
                if (rocket == null && Application.isPlaying)
                    rocket = gameObject.AddComponent<PlayerRocketController>();
            }
            if (rocket != null) rocket.Initialize(this);
            return rocket;
        }
    }
    #endregion

    #region Unity Callbacks

    private void Awake()
    {
        if (Rb != null)
            Rb.collisionDetectionMode = Rb.isKinematic
                ? CollisionDetectionMode.ContinuousSpeculative : CollisionDetectionMode.ContinuousDynamic;

        if (Glow != null)
            Glow.enabled = false;

        Body = new PlayerBodyContext(this);
        Carry = new PlayerCarry(this);
        actionController = new PlayerActionController(this);
        EnsureInteractionCasts();
        interact = new PlayerInteract(this);
        ThrowTrajectory = new PlayerThrowTracker(this);
        _ = Rocket;
    }

    private void Update()
    {
        if (!isInitialized) return;

#if UNITY_EDITOR
        if (stateResolver is LocalPlayerStateResolver &&
            UnityEngine.InputSystem.Keyboard.current != null &&
            UnityEngine.InputSystem.Keyboard.current.pKey.wasPressedThisFrame)
        {
            Health.DebugDepleteHealth();
        }
#endif

        stateResolver.UpdateTick();
        Carry.Tick();
        if (!Carry.Handle(stateResolver.CurrentState.Interaction))
            interact.Handle(stateResolver.CurrentState.Interaction);
        actionController.UpdateTick(stateResolver.CurrentState);
    }

    private void LateUpdate()
    {
        if (isInitialized) interact.UpdateThrowPreparation();
    }

    private void OnDisable()
    {
        Carry?.Disconnect();
        interact?.CancelThrowPreparation();
    }

    private void FixedUpdate()
    {
        if (!isInitialized) return;

        stateResolver.FixedTick();
        Carry.FixedTick();
        actionController.FixedTick(stateResolver.CurrentState);
    }

    private void OnCollisionEnter(Collision collision)
    {
        TryBounceOnBed(collision);
    }

    private void OnCollisionStay(Collision collision)
    {
        TryBounceOnBed(collision);
    }

    private void OnDestroy()
    {
        ThrowTrajectory?.Dispose();
        if (Health != null)
        {
            Health.DamageRequested -= SendDamage;
        }

        if (PlayerSpawnManager.Instance == null) return;

        PlayerSpawnManager.Instance.UnregisterPlayer(this);
    }

    #endregion

    // Initialize player identity and state resolution.
    public void Initialize(string id)
    {
        Rocket?.StopFlight();
        PlayerId = id;
        RoleBodySlot = 0;
        PlayerAppearanceCatalog.Apply(this, id);

        if (Health != null)
        {
            Health.DamageRequested -= SendDamage;
        }

        bool isMine = PlayerSpawnManager.Instance.IsMine(PlayerId);
        Health = new PlayerHealthData(MaxHealth, DamageCooldown, isMine);
        Health.DamageRequested += SendDamage;

        SetLocalControlActive(isMine);

        stateResolver = isMine
            ? new LocalPlayerStateResolver(this)
            : new RemotePlayerStateResolver(this);

        GetComponent<PlayerHitFeedback>()?.BindHealth(Health, isMine);

        PlayerSpawnManager.Instance.RegisterPlayer(this);

        isInitialized = true;
    }

    // Bind the local camera and its tracking targets.
    public void BindCamera(Camera cam, CinemachineCamera virtualCam)
    {
        playerCamera = cam;
        if (CameraInteractionCast != null)
            CameraInteractionCast.Origin = cam != null ? cam.transform : transform;
        virtualCamera = virtualCam;
        if (cam != null && cam.TryGetComponent(out CameraOcclusionController occlusion))
            occlusion.BindPlayer(this, virtualCam);
        CameraController?.BindCamera(virtualCam);
        virtualCamera.Target.TrackingTarget = CameraFollowTarget;
        virtualCamera.Target.LookAtTarget = CameraLookAtTarget;
    }

    private void TryBounceOnBed(Collision collision)
    {
        if (!isInitialized || stateResolver is not LocalPlayerStateResolver) return;
        if (stateResolver.CurrentState.PhysicalMode != PlayerPhysicalMode.Default ||
            actionController.IsRagdollActive || Rocket.IsFlying) return;

        actionController.Movement.TryBounceOnBed(collision);
    }

    private void EnsureInteractionCasts()
    {
        // Older scenes without probe references retain their serialized aiming settings.
        if (InteractionCasts != null && InteractionCasts.Length > 0) return;

        PhysicsCastProbe nearCast = gameObject.AddComponent<PhysicsCastProbe>();
        nearCast.Origin = FacingRoot != null ? FacingRoot : transform;
        nearCast.OriginCollider = Col;
        nearCast.Distance = 0.5f;
        nearCast.LayerMask = InteractLayerMask;
        nearCast.DebugCast = DebugInteraction;
        nearCast.DebugColor = Color.green;

        CameraInteractionCast = gameObject.AddComponent<PhysicsCastProbe>();
        CameraInteractionCast.Type = PhysicsCastProbe.CastType.SphereCast;
        CameraInteractionCast.Origin = playerCamera != null ? playerCamera.transform : transform;
        CameraInteractionCast.StartOffset = InteractRayStartOffset;
        CameraInteractionCast.Distance = InteractDistance;
        CameraInteractionCast.Radius = InteractRadius;
        CameraInteractionCast.LayerMask = InteractLayerMask;
        CameraInteractionCast.DebugCast = DebugInteraction;
        InteractionCasts = new[] { nearCast, CameraInteractionCast };
    }

    private void SetLocalControlActive(bool isMine)
    {
        if (playerCamera != null)
        {
            playerCamera.gameObject.SetActive(isMine);
        }

        if (Input != null)
        {
            Input.enabled = isMine;
        }

        if (CameraController != null)
        {
            CameraController.SetLocalControlActive(isMine);
        }

        if (EffectController == null)
        {
            EffectController = GetComponent<PlayerEffectController>();
        }

        if (isMine)
        {
            if (focusHighlight == null) focusHighlight = GetComponent<PlayerFocusHighlight>();
            if (focusHighlight == null) focusHighlight = gameObject.AddComponent<PlayerFocusHighlight>();
            focusHighlight.enabled = true;
            focusHighlight.Initialize(this);
        }
        else if (focusHighlight != null) focusHighlight.enabled = false;

    }

    private void SendDamage(int dmg, bool fromPlayer)
    {
        if (stateResolver is not LocalPlayerStateResolver || Server.ServerManager.Instance == null) return;
        var packet = new Protocol.PlayerDamagePacket { PlayerId = PlayerId, Damage = dmg, FromPlayer = fromPlayer };
        _ = Server.ServerManager.Instance.SendData(Protocol.PacketSerializer.Serialize(packet));
    }

}
