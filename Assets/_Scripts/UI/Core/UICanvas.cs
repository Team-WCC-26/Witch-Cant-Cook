using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

public class UICanvas : MonoBehaviour
{
    [SerializeField] private List<Transform> parents = new List<Transform>();
    public static bool isSet { get; private set; }
    private readonly UniTaskCompletionSource<LobbyRouterUI> lobbyReady = new();

    #region Unity Callbacks
    private async void Start()
    {
        CancellationToken token = this.GetCancellationTokenOnDestroy();
        try
        {
            if (gameObject.scene.name == "MainScene" && GetComponentInChildren<DemoCompleteUI>(true) == null)
            {
                GameObject demoComplete = Resources.Load<GameObject>("UI/DemoCompleteUI");
                if (demoComplete != null) Instantiate(demoComplete, transform, false);
                else Debug.LogError("DemoCompleteUI prefab is missing from Resources/UI.", this);
            }

            if (UIManager.Instance == null) throw new InvalidOperationException("UIManager is missing.");
            UIManager.SetParents(parents);

            // GameManager owns preloading; show the initial UI after its assets are cached.
            await UniTask.WaitUntil(() => ResourceManager.Instance != null && ResourceManager.Instance.IsPreloaded,
                cancellationToken: token);
            LobbyRouterUI lobby = await UIManager.Show<LobbyRouterUI>();
            lobbyReady.TrySetResult(lobby);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            lobbyReady.TrySetCanceled(token);
        }
        catch (Exception error)
        {
            lobbyReady.TrySetException(error);
            Debug.LogException(error, this);
        }
    }
    #endregion

    internal async UniTask WaitForLobbyAsync(CancellationToken token)
    {
        LobbyRouterUI lobby = await lobbyReady.Task.AttachExternalCancellation(token);
        await lobby.WaitForInitialListAsync(token);
    }
}
