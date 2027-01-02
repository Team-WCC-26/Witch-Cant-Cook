using System.Collections.Generic;
using Unity.Cinemachine;
using UnityEngine;

public sealed class PlayerCameraController : MonoBehaviour
{
    [Header("Brain")]
    [SerializeField] private PlayerBrain brain = null;
    private PlayerInputHandler input = null;

    [Header("Refs")]
    [SerializeField] private Transform yawRoot = null;
    [SerializeField] private Transform pitchRoot = null;

    [Header("Cursor Setting")]
    [SerializeField] private bool lockCursor = true;

    [Header("Tune Setting")]
    [SerializeField] private float cameraSensitivity = 0.12f;
    [SerializeField] private bool invertY = false;
    [SerializeField] private float minPitch = -70f;
    [SerializeField] private float maxPitch = 70f;

    [Header("Trash Can Camera")]
    [SerializeField, Min(0.01f)] private float distanceDamping = 0.3f;
    private CinemachineThirdPersonFollow cameraFollow;
    private float normalCameraDistance;
    private float distanceVelocity;
    private bool normalObstacleAvoidance;
    private float trashCanBlend;
    private float trashCanBlendVelocity;
    private Vector3 trashCanTargetPos;
    private float trashCanPitch;
    private readonly Dictionary<TrashCanInteraction, float> trashCanDistances = new();

    private float yawDeg = 0f;
    private float pitchDeg = 0f;
    public Quaternion YawRotation => Quaternion.Euler(0f, yawDeg, 0f);
    public Vector3 AimDirection => (YawRotation * Quaternion.Euler(pitchDeg, 0f, 0f) * Vector3.forward).normalized;
    public bool IsSpecialViewActive => trashCanDistances.Count > 0 || trashCanBlend > 0f;

    private Vector3 itemPointLocalPosition;
    private Quaternion itemPointLocalRotation = Quaternion.identity;

    private Vector3 throwPointLocalPosition;
    private Quaternion throwPointLocalRotation = Quaternion.identity;

    private bool canControlCamera = false;
    private Vector3 yawRootLocalPos;

#if WCC_TEST_TOOLS
    private bool performanceRotationActive;
    private float performanceInitialYaw;
    private float performanceInitialPitch;
    private float performanceYawOffset;
    private bool performancePreviousInputBlocked;
    public bool IsPerformanceRotationActive => performanceRotationActive;
#endif

    #region Unity Callbacks
    private void Awake()
    {
        if (brain == null && !TryGetComponent(out brain))
        {
            Debug.LogWarning("PlayerBrain is not assigned.");
            return;
        }

        input = brain.Input;

        yawDeg = NormalizeAngle(brain.transform.eulerAngles.y);

        if (brain.ItemPoint != null)
        {
            itemPointLocalPosition = brain.transform.InverseTransformPoint(
                brain.ItemPoint.position
            );
            itemPointLocalRotation = Quaternion.Inverse(brain.transform.rotation)
                * brain.ItemPoint.rotation;
        }

        if (brain.ThrowPoint != null)
        {
            Transform throwPoint = brain.ThrowPoint.transform;
            throwPointLocalPosition = brain.transform.InverseTransformPoint(
                throwPoint.position
            );
            throwPointLocalRotation = Quaternion.Inverse(brain.transform.rotation)
                * throwPoint.rotation;
        }

        if (yawRoot == null)
        {
            Debug.LogWarning("yawRoot is not assigned.");
        }
        else
        {
            yawRootLocalPos = yawRoot.localPosition;
            yawRoot.localRotation = Quaternion.identity;
        }

        if (pitchRoot == null)
        {
            Debug.LogWarning("pitchRoot is not assigned.");
        }
        else
        {
            pitchDeg = NormalizeAngle(pitchRoot.localEulerAngles.x);
        }
    }

    private void OnEnable()
    {
        if (canControlCamera) CursorController.SetGameplayOwner(this, lockCursor);
    }

    private void OnDisable()
    {
#if WCC_TEST_TOOLS
        EndPerformanceRotation();
#endif
        ResetCameraView();
        CursorController.ReleaseGameplayOwner(this);
    }

    private void Update()
    {
        UpdateCameraView();
        if (input == null || brain == null || yawRoot == null || pitchRoot == null)
        {
            return;
        }
        Vector2 look = CursorController.IsPointerInputAllowed ? input.RawLookDelta : Vector2.zero;
#if WCC_TEST_TOOLS
        if (performanceRotationActive)
        {
            yawDeg = performanceInitialYaw + performanceYawOffset;
            pitchDeg = performanceInitialPitch;
            look = Vector2.zero;
        }
#endif

        if (look.sqrMagnitude >= 0.000001f)
        {
            float sensitivity = cameraSensitivity * GameSettings.Sensitivity;
            float yawDelta = look.x * sensitivity;
            float pitchDelta = look.y * sensitivity * (invertY ? 1f : -1f);

            yawDeg += yawDelta;
            pitchDeg = Mathf.Clamp(pitchDeg + pitchDelta, minPitch, maxPitch);
        }

        Quaternion yawRotation = YawRotation;

        // Follow the displayed body without moving its physics ancestors.
        Vector3 followPos = brain.VisualPos + brain.transform.TransformVector(yawRootLocalPos);
        yawRoot.position = Vector3.Lerp(followPos, trashCanTargetPos, trashCanBlend);
        yawRoot.rotation = yawRotation;
        pitchRoot.localRotation = Quaternion.Euler(Mathf.LerpAngle(pitchDeg, trashCanPitch, trashCanBlend), 0f, 0f);

        if (brain.Animator != null && brain.Animator.enabled)
        {
            brain.Animator.transform.rotation = brain.Carry.Lifting ? brain.Carry.Facing : yawRotation;
        }

        if (brain.ItemPoint != null)
        {
            brain.ItemPoint.SetPositionAndRotation(
                brain.Body.VisualPos + yawRotation * itemPointLocalPosition,
                yawRotation * itemPointLocalRotation
            );
        }

        if (brain.ThrowPoint != null)
        {
            brain.ThrowPoint.transform.SetPositionAndRotation(
                brain.Body.VisualPos + yawRotation * throwPointLocalPosition,
                yawRotation * throwPointLocalRotation
            );
        }
    }

    #endregion

#if WCC_TEST_TOOLS
    /// <summary>Locks local input and saves the current view for a rotation measurement.</summary>
    public bool BeginPerformanceRotation()
    {
        if (performanceRotationActive || !canControlCamera || input == null || input.IsInputBlocked
            || yawRoot == null || pitchRoot == null || IsSpecialViewActive) return false;
        performanceInitialYaw = yawDeg;
        performanceInitialPitch = pitchDeg;
        performanceYawOffset = 0f;
        performancePreviousInputBlocked = input.IsInputBlocked;
        performanceRotationActive = true;
        input.IsInputBlocked = true;
        return true;
    }

    /// <summary>Sets the measured yaw offset from the saved starting view.</summary>
    public void SetPerformanceRotation(float yawOffset)
    {
        if (performanceRotationActive) performanceYawOffset = yawOffset;
    }

    /// <summary>Restores local input and the view after a rotation measurement.</summary>
    public void EndPerformanceRotation()
    {
        if (!performanceRotationActive) return;
        performanceRotationActive = false;
        if (input != null) input.IsInputBlocked = performancePreviousInputBlocked;
        yawDeg = performanceInitialYaw;
        pitchDeg = performanceInitialPitch;
        if (yawRoot != null) yawRoot.rotation = YawRotation;
        if (pitchRoot != null) pitchRoot.localRotation = Quaternion.Euler(pitchDeg, 0f, 0f);
    }
#endif

    public void BindCamera(CinemachineCamera virtualCamera)
    {
        ResetCameraView();
        cameraFollow = virtualCamera != null ? virtualCamera.GetComponent<CinemachineThirdPersonFollow>() : null;
        if (cameraFollow != null)
        {
            normalCameraDistance = cameraFollow.CameraDistance;
            normalObstacleAvoidance = cameraFollow.AvoidObstacles.Enabled;
        }
    }

    public void SetTrashCanView(TrashCanInteraction source, float offset)
    {
        if (offset > 0f) trashCanDistances[source] = offset;
        else trashCanDistances.Remove(source);
    }

    public void SetLocalControlActive(bool isActive)
    {
        if (!isActive)
        {
            if (canControlCamera)
            {
                CursorController.ReleaseGameplayOwner(this);
            }

            canControlCamera = false;
            enabled = false;
            return;
        }

        canControlCamera = true;
        enabled = true;
        CursorController.SetGameplayOwner(this, lockCursor);
    }

    public void ResetForRespawn(Quaternion rot)
    {
        ResetCameraView();
        yawDeg = NormalizeAngle(rot.eulerAngles.y);
        pitchDeg = 0f;
        if (yawRoot != null)
            yawRoot.SetPositionAndRotation(brain.VisualPos + brain.transform.TransformVector(yawRootLocalPos), YawRotation);
        if (pitchRoot != null) pitchRoot.localRotation = Quaternion.identity;
    }

    private void UpdateCameraView()
    {
        if (cameraFollow == null || !canControlCamera) return;
        if (trashCanDistances.Count == 0 && trashCanBlend == 0f) return;
        float offset = 0f;
        TrashCanInteraction activeTrashCan = null;
        foreach (var entry in trashCanDistances)
        {
            if (entry.Key == null || !entry.Key.isActiveAndEnabled || entry.Value <= offset) continue;
            offset = entry.Value;
            activeTrashCan = entry.Key;
        }
        if (activeTrashCan != null)
        {
            trashCanTargetPos = activeTrashCan.CameraTargetPos;
            trashCanPitch = activeTrashCan.CameraPitch;
        }
        trashCanBlend = Mathf.SmoothDamp(trashCanBlend, activeTrashCan != null ? 1f : 0f,
            ref trashCanBlendVelocity, distanceDamping, Mathf.Infinity, Time.deltaTime);
        // Keep container walls from pulling the overhead camera back inside.
        cameraFollow.AvoidObstacles.Enabled = normalObstacleAvoidance
            && activeTrashCan == null && trashCanBlend < 0.001f;
        cameraFollow.CameraDistance = Mathf.SmoothDamp(cameraFollow.CameraDistance,
            normalCameraDistance + offset, ref distanceVelocity, distanceDamping,
            Mathf.Infinity, Time.deltaTime);
        if (activeTrashCan == null && trashCanBlend < 0.001f
            && Mathf.Abs(cameraFollow.CameraDistance - normalCameraDistance) < 0.001f)
            ResetCameraView();
    }

    private void ResetCameraView()
    {
        if (cameraFollow != null)
        {
            cameraFollow.CameraDistance = normalCameraDistance;
            cameraFollow.AvoidObstacles.Enabled = normalObstacleAvoidance;
        }
        distanceVelocity = 0f;
        trashCanBlend = 0f;
        trashCanBlendVelocity = 0f;
        trashCanDistances.Clear();
    }

    private static float NormalizeAngle(float euler)
    {
        float value = euler;
        if (value > 180f)
        {
            value -= 360f;
        }

        return value;
    }

}
