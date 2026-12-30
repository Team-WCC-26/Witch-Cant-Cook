using UnityEngine;

// Keep the game room dependency here so a new server transport can replace this bridge.
internal sealed class RoomVoiceBridge : MonoBehaviour
{
    private VivoxRoomVoice voice;
    private LobbyHudState lobby;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Initialize()
    {
        var owner = new GameObject(nameof(RoomVoiceBridge));
        DontDestroyOnLoad(owner);
        owner.AddComponent<RoomVoiceBridge>();
    }

    private void Awake()
    {
        lobby = RoomHudSession.Instance.Lobby;
        voice = new VivoxRoomVoice(() => lobby.RoomCode);
    }

    private void Update() => voice.Tick();

    private void OnDestroy() => voice?.Stop();
}
