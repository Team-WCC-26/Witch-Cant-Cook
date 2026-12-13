using Protocol;
using Server;
using UnityEngine;

public abstract class IngredientTrait : MonoBehaviour
{
    public bool IsTraitAvailable
    {
        get
        {
            IngredientReaction reaction = GetComponentInParent<IngredientReaction>(true);
            return isActiveAndEnabled && (reaction == null || !reaction.AreSpecialTraitsDisabled);
        }
    }

    private void OnEnable()
    {
        if (!IsTraitAvailable) { enabled = false; return; }
        StartTrait();
    }

    private void OnDisable()
    {
        StopTrait();
    }

    protected virtual void StartTrait() { }
    protected virtual void StopTrait() { }

    internal static bool TryReportCollision(CatchableObj ingredient, Collider other, PlayerBrain actor = null)
    {
        if (ingredient == null || ingredient.NetworkId <= 0 || other == null ||
            other.isTrigger || other.transform.IsChildOf(ingredient.transform)) return false;

        ServerManager server = ServerManager.Instance;
        PlayerSpawnManager players = PlayerSpawnManager.Instance;
        if (server == null || !server.IsConnected || players == null || string.IsNullOrEmpty(players.MyID))
            return false;

        string reporterId = actor != null ? actor.PlayerId : other.GetComponentInParent<PlayerBrain>()?.PlayerId;
        if (string.IsNullOrEmpty(reporterId))
            reporterId = other.GetComponentInParent<CatchableObj>()?.LastHolderPlayerId;
        if (string.IsNullOrEmpty(reporterId))
            reporterId = ingredient.LastHolderPlayerId;

        // Contacts without an owner still drive ingredient effects. Pick one reporting client.
        if (string.IsNullOrEmpty(reporterId))
        {
            reporterId = players.MyID;
            foreach (PlayerBrain player in players.Players)
                if (player != null && !string.IsNullOrEmpty(player.PlayerId) &&
                    string.CompareOrdinal(player.PlayerId, reporterId) < 0)
                    reporterId = player.PlayerId;
        }
        if (!players.IsMine(reporterId)) return false;

        _ = server.SendData(PacketSerializer.Serialize(new IngredientCollisionPacket { EntityId = ingredient.NetworkId }));
        return true;
    }

    /// <summary>
    /// 오브젝트 풀로 Ingredient를 반납함 - 실제로는 Destroy 패킷 전송만 함
    /// </summary>
    /// <param name="catchable"></param>
    public void PushIngredientToPool(CatchableObj catchable)
    {
        if (catchable == null)
        {
            Debug.LogError("IngredientTrait: PushIngredientToPool - catchable is null");
            return;
        }

        EntityDestroyPacket packet = new()
        {
            EntityId = catchable.NetworkId
        };
        _ = ServerManager.Instance.SendData(PacketSerializer.Serialize(packet));

    }

}
