using UnityEngine;

[DisallowMultipleComponent]
[RequireComponent(typeof(BoxCollider))]
[DefaultExecutionOrder(-100)]
public sealed class KitchenMovementArea : MonoBehaviour
{
    private BoxCollider area;
    private StageLogCollector stageLogs;
    private PlayerBrain previousPlayer;
    private Vector3 previousPosition;
    private uint previousSampleVersion;

    private void Reset()
    {
        GetComponent<BoxCollider>().isTrigger = true;
    }

    private void Awake()
    {
        area = GetComponent<BoxCollider>();
        stageLogs = RoomHudSession.Instance.StageLogs;
    }

    private void OnDisable()
    {
        previousPlayer = null;
    }

    private void FixedUpdate()
    {
        if (!stageLogs.IsCollecting || !area.enabled || !area.isTrigger)
        {
            previousPlayer = null;
            return;
        }

        PlayerSpawnManager players = PlayerSpawnManager.Instance;
        if (players == null || string.IsNullOrEmpty(players.MyID) ||
            !players.TryGetPlayer(players.MyID, out PlayerBrain player) || player == null ||
            !player.isActiveAndEnabled || player.Rb == null ||
            player.StateResolver is not LocalPlayerStateResolver stateResolver)
        {
            previousPlayer = null;
            return;
        }

        // 구역과 로컬 플레이어를 관측한 회차는 이동이 없더라도 0m로 기록한다.
        if (!stageLogs.HasKitchenDistanceMeasurement)
            stageLogs.AddKitchenDistance(0f);

        Vector3 position = player.Rb.position;
        if (stateResolver.CurrentState.PhysicalMode != PlayerPhysicalMode.Default ||
            player.ActionController.IsRagdollActive || player.ActionController.Movement.IsForcedMovementActive ||
            player.Rocket.IsFlying || !Contains(position))
        {
            previousPlayer = null;
            return;
        }

        uint sampleVersion = stageLogs.KitchenDistanceSampleVersion;
        if (previousPlayer == player && previousSampleVersion == sampleVersion)
        {
            Vector3 displacement = position - previousPosition;
            stageLogs.AddKitchenDistance(new Vector2(displacement.x, displacement.z).magnitude);
        }

        previousPlayer = player;
        previousPosition = position;
        previousSampleVersion = sampleVersion;
    }

    private bool Contains(Vector3 position)
    {
        Vector3 relative = area.transform.InverseTransformPoint(position) - area.center;
        Vector3 halfSize = area.size * 0.5f;
        return Mathf.Abs(relative.x) <= halfSize.x &&
            Mathf.Abs(relative.y) <= halfSize.y &&
            Mathf.Abs(relative.z) <= halfSize.z;
    }
}
