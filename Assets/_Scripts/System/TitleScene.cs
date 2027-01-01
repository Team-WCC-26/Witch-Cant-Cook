using Cysharp.Threading.Tasks;
using Server;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Wcc.P2P;

public class TitleScene : MonoBehaviour
{
    [Header("UI Elements")]
    [SerializeField] private Button BTN_start;
    [SerializeField] private Button BTN_Exit;
    [SerializeField] private GameObject loadingPanel;
    [SerializeField] private RectTransform spinner;
    [SerializeField] private TMP_Text loadingStatusText;

    [Header("Rotation Settings")]
    [SerializeField] private float rotateSpeed = 100f;

    private const string MainSceneName = "MainScene";
    [Header("Ingredient Prewarm")]
    [SerializeField, Min(0)] private int ingredientPrewarmCount = 50;
    [SerializeField, Min(5f)] private float initializationTimeoutSeconds = 180f;

    private readonly Dictionary<string, int> _prewarmTargets = new()
    {
        // Pool keys must be individual prefab addresses, not the Tools group/label.
        { "Knife", 5 },
        { "Plate", 5 },
        { "Pan", 5 }
    };

    private bool isLoading;
    private float loadingStartedAt;
    private float phaseStartedAt;
    private float nextStatusUpdateAt;
    private string loadingPhase = "Waiting to start";
    private string latestLoadingIssue;
    private string sceneProgress;
    private readonly StringBuilder statusBuilder = new();
    private Button retryButton;

    private void OnEnable()
    {
        if (loadingPanel != null && loadingPanel.activeInHierarchy)
            Application.logMessageReceived += OnLogMessage;
    }

    private void OnDisable()
    {
        Application.logMessageReceived -= OnLogMessage;

        if (SteamLobbyManager.Instance != null)
        {
            SteamLobbyManager.Instance.OnInviteLobbyJoinRequested -= HandleInviteOnTitle;
        }
    }

    void Start()
    {
        if (BTN_Exit == null)
        {
            foreach (Button button in FindObjectsByType<Button>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (button.name != "BTN_Exit" || button.gameObject.scene != gameObject.scene) continue;
                BTN_Exit = button;
                break;
            }
        }
        if (BTN_Exit != null) BTN_Exit.onClick.AddListener(QuitGame);


        BTN_start.onClick.AddListener(OnClickStartBTN);
        if (loadingPanel != null) loadingPanel.SetActive(false);

        InitializeP2POnTitle();
    }

    private void InitializeP2POnTitle()
    {
        ServerManager server = ServerManager.Instance;
        if (server == null) return;

        // 로컬 ServerData JSON(또는 미존재 시 Task.WhenAll 병렬 시트 fetch)을 타이틀 로딩 동안 백그라운드로 사전 캐시한다
        server.PreloadServerDataAsync().Forget();

        if (server.TransportMode != NetworkTransportMode.SteamP2P) return;

        // SteamP2P 모드에서는 타이틀에서 SteamAPI 및 친구 초대(+connect_lobby / GameLobbyJoinRequested_t) 리스너를 사전 초기화한다
        SteamBootstrap.EnsureInitialized();
        SteamLobbyManager lobbyManager = SteamLobbyManager.EnsureCreated();
        lobbyManager.EnsureCallbacksRegistered();

        lobbyManager.OnInviteLobbyJoinRequested -= HandleInviteOnTitle;
        lobbyManager.OnInviteLobbyJoinRequested += HandleInviteOnTitle;

        if (lobbyManager.PendingLaunchLobbyId != 0)
        {
            Debug.Log($"[TitleScene] +connect_lobby({lobbyManager.PendingLaunchLobbyId}) 감지 - 자동 진입을 시작합니다.");
            OnClickStartBTN();
        }
    }

    private void HandleInviteOnTitle(ulong lobbyId)
    {
        if (this == null || !isActiveAndEnabled) return;

        Debug.Log($"[TitleScene] 타이틀 화면에서 Steam 친구 초대({lobbyId}) 수신 - 메인 씬 진입을 시작합니다.");
        OnClickStartBTN();
    }

    public void QuitGame()
    {
        if (LoadingTransition.IsActive) return;
#if UNITY_EDITOR
        UnityEditor.EditorApplication.isPlaying = false;
#else
        Application.Quit();
#endif
    }

    private void PrepareLoadingText()
    {
        // UI_Load was authored as 100x100, which forced its debug text down to 12px.
        if (loadingPanel.transform is RectTransform panelRect)
        {
            panelRect.anchorMin = Vector2.zero;
            panelRect.anchorMax = Vector2.one;
            panelRect.offsetMin = Vector2.zero;
            panelRect.offsetMax = Vector2.zero;
        }
        if (loadingStatusText == null)
        {
            foreach (TMP_Text candidate in loadingPanel.GetComponentsInChildren<TMP_Text>(true))
            {
                if (candidate.name != "TMP_load") continue;
                loadingStatusText = candidate;
                break;
            }
        }

        if (loadingStatusText == null)
        {
            var textObject = new GameObject("LoadingDebugText", typeof(RectTransform));
            textObject.transform.SetParent(loadingPanel.transform, false);
            loadingStatusText = textObject.AddComponent<TextMeshProUGUI>();
        }

        loadingStatusText.gameObject.SetActive(true);
        loadingStatusText.transform.SetAsLastSibling();
        loadingStatusText.raycastTarget = false;
        loadingStatusText.richText = false;
        loadingStatusText.color = Color.white;
        loadingStatusText.alignment = TextAlignmentOptions.TopLeft;
        loadingStatusText.enableAutoSizing = false;
        loadingStatusText.fontSize = 30f;
        loadingStatusText.overflowMode = TextOverflowModes.Truncate;
        RectTransform rect = loadingStatusText.rectTransform;
        rect.anchorMin = new Vector2(.04f, .14f);
        rect.anchorMax = new Vector2(.96f, .85f);
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;

        retryButton = Instantiate(BTN_start, loadingPanel.transform);
        retryButton.name = "RetryLoading";
        retryButton.onClick = new Button.ButtonClickedEvent();
        retryButton.onClick.AddListener(OnClickStartBTN);
        RectTransform retryRect = (RectTransform)retryButton.transform;
        retryRect.anchorMin = retryRect.anchorMax = new Vector2(.5f, .06f);
        retryRect.anchoredPosition = Vector2.zero;
        retryRect.sizeDelta = new Vector2(300f, 60f);
        TMP_Text retryLabel = retryButton.GetComponentInChildren<TMP_Text>(true);
        if (retryLabel != null)
        {
            retryLabel.text = "Retry loading";
            retryLabel.enableAutoSizing = false;
            retryLabel.fontSize = 28f;
        }
        retryButton.gameObject.SetActive(false);
    }

    private void Update()
    {
        if (loadingPanel == null || !loadingPanel.activeInHierarchy || !isLoading) return;
        if (spinner != null) spinner.Rotate(0, 0, -rotateSpeed * Time.unscaledDeltaTime);
        if (Time.realtimeSinceStartup < nextStatusUpdateAt) return;
        nextStatusUpdateAt = Time.realtimeSinceStartup + .2f;
        RefreshLoadingText();
    }

    private void SetLoadingPhase(string phase)
    {
        loadingPhase = phase;
        phaseStartedAt = Time.realtimeSinceStartup;
        Debug.Log($"[TitleLoading] {phase}");
    }

    private void RefreshLoadingText()
    {
        if (loadingPanel == null || !loadingPanel.activeInHierarchy || loadingStatusText == null) return;
        float now = Time.realtimeSinceStartup;
        statusBuilder.Clear();
        statusBuilder.AppendLine($"Loading: {loadingPhase}");
        statusBuilder.AppendLine($"Elapsed: {now - loadingStartedAt:F1}s | This step: {now - phaseStartedAt:F1}s");

        // Read the existing load state; never restart data/resource initialization for diagnostics.
        DataManager data = FindFirstObjectByType<DataManager>();
        if (data == null) statusBuilder.AppendLine("Tables: waiting for DataManager");
        else
        {
            statusBuilder.AppendLine($"Tables: {data.LoadingStatus}");
            statusBuilder.AppendLine($"Rows: Ingredient {data.GetIngredient().Count}, Stat {data.GetIngredientStat().Count}, Recipe {data.GetRecipe().Count}");
            statusBuilder.AppendLine($"Rows: Combination {data.GetIngredientCombination().Count}, Group {data.GetIngredientGroup().Count}, Stage {data.GetStage().Count}");
        }

        ResourceManager resources = FindFirstObjectByType<ResourceManager>();
        statusBuilder.AppendLine(resources == null ? "Assets: waiting for ResourceManager" : $"Assets: {resources.LoadingStatus}");
        statusBuilder.AppendLine($"Sprites: {SpriteCache.LoadingStatus}");
        if (!string.IsNullOrEmpty(sceneProgress)) statusBuilder.AppendLine(sceneProgress);
        if (!string.IsNullOrEmpty(latestLoadingIssue)) statusBuilder.AppendLine($"Latest issue: {latestLoadingIssue}");
        loadingStatusText.text = statusBuilder.ToString();
    }

    private void OnLogMessage(string message, string stackTrace, LogType type)
    {
        if (type != LogType.Warning && type != LogType.Error && type != LogType.Exception) return;
        if (!isLoading && !message.Contains("[DataManager]") && !message.Contains("[GSpread]") &&
            !message.Contains("[ResourceManager]") && !message.Contains("Sprite cache")) return;
        int lineEnd = message.IndexOfAny(new[] { '\r', '\n' });
        string firstLine = lineEnd >= 0 ? message.Substring(0, lineEnd) : message;
        latestLoadingIssue = firstLine.Length > 240 ? firstLine.Substring(0, 240) + "..." : firstLine;
    }

    void OnClickStartBTN()
    {
        if (isLoading || LoadingTransition.IsActive) return;
        StartGameSequence().Forget();
    }

    private async UniTask StartGameSequence()
    {
        CancellationToken token = this.GetCancellationTokenOnDestroy();
        isLoading = true;
        loadingStartedAt = Time.realtimeSinceStartup;
        latestLoadingIssue = null;
        sceneProgress = null;
        BTN_start.interactable = false;

        try
        {
            await LoadingTransition.RunAsync(async () =>
            {
                SetLoadingPhase("Waiting for tables");
                DataManager data = FindFirstObjectByType<DataManager>();
                if (data == null) throw new InvalidOperationException("DataManager is missing from the starting scene.");
                if (data.HasLoadingFailed) data.InitWithProgress(null, null);
                await WaitForInitialization(() => data.IsDataLoaded, () => data.LoadingError, token);
                SetLoadingPhase("Waiting for Addressables / sprites");
                ResourceManager resources = FindFirstObjectByType<ResourceManager>();
                if (resources == null) throw new InvalidOperationException("ResourceManager is missing from the starting scene.");
                if (resources.HasLoadingFailed) resources.Init().Forget(error => Debug.LogException(error));
                await WaitForInitialization(() => resources.IsPreloaded, () => resources.LoadingError, token);
                SetLoadingPhase($"Prewarming ingredient pools ({ingredientPrewarmCount} per prefab)");
                // Give the loading animation a rendered frame before synchronous pool creation.
                await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate, token);
                IngredientSpawnProcessor.PrewarmIngredients(ingredientPrewarmCount);
                foreach (var pair in _prewarmTargets)
                {
                    SetLoadingPhase($"Prewarming pool: {pair.Key} ({pair.Value})");
                    await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate, token);
                    if (!resources.TryGetAsset<GameObject>(pair.Key, out _))
                        throw new InvalidOperationException($"Tool prefab is not loaded: {pair.Key}. Check its Addressables address.");
                    ObjectPoolManager pool = ObjectPoolManager.Instance;
                    int missing = Mathf.Max(0, pair.Value - pool.GetPooledCount(pair.Key));
                    if (missing > 0) pool.PrewarmPool(pair.Key, missing);
                }
                SetLoadingPhase("Loading MainScene");
                if (!await LoadSceneAsync(MainSceneName))
                    throw new InvalidOperationException($"Scene could not be loaded: {MainSceneName}");
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The title object may be destroyed by scene activation.
        }
        catch (Exception error)
        {
            Debug.LogException(error);
        }
        finally
        {
            if (this != null)
            {
                isLoading = false;
                BTN_start.interactable = true;
            }
        }
    }

    private async UniTask WaitForInitialization(Func<bool> isComplete, Func<string> getError, CancellationToken token)
    {
        float deadline = Time.realtimeSinceStartup + initializationTimeoutSeconds;
        while (!isComplete())
        {
            string error = getError();
            if (!string.IsNullOrEmpty(error)) throw new InvalidOperationException(error);
            if (Time.realtimeSinceStartup >= deadline)
                throw new TimeoutException($"{loadingPhase} exceeded {initializationTimeoutSeconds:0}s.");
            await UniTask.Yield(token);
        }
    }

    /// <summary>Loads the destination and waits for the lobby UI to initialize.</summary>
    public async UniTask<bool> LoadSceneAsync(string sceneName)
    {
        AsyncOperation load = SceneManager.LoadSceneAsync(sceneName);
        if (load == null) return false;
        await load;

        if (sceneName == MainSceneName)
        {
            try
            {
                Scene loaded = SceneManager.GetSceneByName(sceneName);
                UICanvas lobbyCanvas = null;
                foreach (GameObject root in loaded.GetRootGameObjects())
                {
                    lobbyCanvas = root.GetComponentInChildren<UICanvas>();
                    if (lobbyCanvas != null) break;
                }
                if (lobbyCanvas == null)
                    throw new InvalidOperationException("MainScene has no active UICanvas.");
                using var timeout = new CancellationTokenSource();
                using var timer = timeout.CancelAfterSlim(TimeSpan.FromSeconds(initializationTimeoutSeconds), DelayType.Realtime);
                await lobbyCanvas.WaitForLobbyAsync(timeout.Token);
            }
            catch
            {
                await SceneManager.LoadSceneAsync("TitleScene");
                throw;
            }
        }
        return true;
    }
}
