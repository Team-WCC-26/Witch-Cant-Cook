using UnityEngine;

public sealed class StageRespawnController : MonoBehaviour
{
    internal static StageRespawnController Active { get; private set; }
    public static bool IsInputBlocked => SettingsUI.BlocksInput;

    private void Awake() => Active = this;

    private void OnDestroy()
    {
        if (Active == this) Active = null;
    }

    internal static bool CanRespawn()
    {
        PlayerSpawnManager players = PlayerSpawnManager.Instance;
        return players != null && !string.IsNullOrEmpty(players.MyID) &&
            players.TryGetPlayer(players.MyID, out PlayerBrain player) && player != null &&
            player.Health != null && !player.Health.IsRagdoll;
    }

    internal bool TryRespawn()
    {
        if (!isActiveAndEnabled || !CanOpen() || !CanRespawn()) return false;
        PlayerSpawnManager players = PlayerSpawnManager.Instance;
        return players.RespawnPlayer(players.MyID);
    }

    internal static bool CanOpen()
    {
        return RoomHudSession.Instance.State.IsStageRunning &&
            StageReturnFlow.Instance.State.Phase == StageReturnPhase.Playing &&
            !StageReturnFlow.IsInputBlocked;
    }

}
