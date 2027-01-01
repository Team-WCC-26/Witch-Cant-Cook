using System;
using UnityEngine;

// Loads existing prefabs; never constructs UI controls or a Canvas at runtime.
public sealed class RoomHudPresenter : MonoBehaviour
{
    private enum RoomHudMode
    {
        Uninitialized,
        OutsideRoom,
        Lobby,
        Stage,
        Settlement
    }

    internal static RoomHudPresenter Current { get; private set; }
    internal bool IsRoomHudReady => !switching && shownMode == RoomHudMode.Lobby;

    private RoomHudSession session;
    private StageReturnFlow returnFlow;
    private UIManager manager;
    private RoomHudMode shownMode = RoomHudMode.Uninitialized;
    private bool dirty = true;
    private bool switching;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Initialize()
    {
        var owner = new GameObject(nameof(RoomHudPresenter));
        DontDestroyOnLoad(owner);
        owner.AddComponent<RoomHudPresenter>();
    }

    private void OnEnable()
    {
        Current = this;
        session = RoomHudSession.Instance;
        session.Changed += OnChanged;
        returnFlow = StageReturnFlow.Instance;
        returnFlow.Changed += OnChanged;
        dirty = true;
        shownMode = RoomHudMode.Uninitialized;
    }

    private void OnDisable()
    {
        if (Current == this) Current = null;
        if (session != null) session.Changed -= OnChanged;
        if (returnFlow != null) returnFlow.Changed -= OnChanged;
    }

    private void OnChanged() { dirty = true; Present(); }
    private void Update() { if (dirty) Present(); }

    private async void Present()
    {
        if (switching || session == null) return;
        if (manager == null) manager = FindFirstObjectByType<UIManager>();
        if (manager == null || !manager.HasUIParents) return;
        RoomHudMode mode = !session.Lobby.IsInRoom ? RoomHudMode.OutsideRoom
            : returnFlow.State.IsInSettlementFlow ? RoomHudMode.Settlement
            : session.Lobby.IsActive ? RoomHudMode.Lobby : RoomHudMode.Stage;
        dirty = false;
        if (shownMode == mode) return;
        switching = true;
        bool showInteraction = mode == RoomHudMode.Lobby || mode == RoomHudMode.Stage;
        try
        {
            if (mode != RoomHudMode.Lobby) UIManager.Hide<LobbyHudUI>();
            if (mode != RoomHudMode.Stage) UIManager.Hide<StageHudUI>();
            if (!showInteraction) UIManager.Hide<InteractionUI>();
            if (mode == RoomHudMode.Lobby) await UIManager.Show<LobbyHudUI>();
            if (mode == RoomHudMode.Stage) await UIManager.Show<StageHudUI>(true);
            if (showInteraction) await UIManager.Show<InteractionUI>();
            shownMode = mode;
        }
        catch (Exception exception)
        {
            Debug.LogException(exception, this);
        }
        finally { switching = false; }
    }
}
