using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;

internal static class LoadingTransition
{
    #region Transition

    private const string ScenePath = "Assets/_Scenes/LoadingScene.unity";

    internal static bool IsActive { get; private set; }

    internal static async UniTask RunAsync(Func<UniTask> work)
    {
        if (IsActive)
            throw new InvalidOperationException("A loading transition is already running.");

        IsActive = true;
        var disabledEventSystems = new List<EventSystem>();
        void BlockEventSystems()
        {
            foreach (EventSystem system in UnityEngine.Object.FindObjectsByType<EventSystem>(FindObjectsSortMode.None))
            {
                if (!system.isActiveAndEnabled) continue;
                system.SetSelectedGameObject(null);
                system.enabled = false;
                disabledEventSystems.Add(system);
            }
        }

        void OnSceneLoaded(Scene scene, LoadSceneMode mode) => BlockEventSystems();

        Scene overlayScene = default;
        GameObject overlay = null;
        RectTransform canvasRect = null;
        Vector2[] restPositions = null;
        SceneManager.sceneLoaded += OnSceneLoaded;
        try
        {
            SettingsUI.CloseForLoading();
            BlockEventSystems();
            AsyncOperation load = SceneManager.LoadSceneAsync(ScenePath, LoadSceneMode.Additive);
            if (load == null)
                throw new InvalidOperationException("The loading scene could not be loaded.");
            await load;

            overlayScene = SceneManager.GetSceneByPath(ScenePath);
            GameObject[] roots = overlayScene.GetRootGameObjects();
            if (roots.Length != 1 || !roots[0].TryGetComponent(out Canvas canvas))
                throw new InvalidOperationException("The loading scene must contain one root Canvas.");

            overlay = canvas.gameObject;
            canvasRect = (RectTransform)canvas.transform;
            restPositions = new Vector2[canvasRect.childCount];
            for (int index = 0; index < restPositions.Length; index++)
                restPositions[index] = ((RectTransform)canvasRect.GetChild(index)).anchoredPosition;

            UnityEngine.Object.DontDestroyOnLoad(overlay);
            canvas.enabled = true;
            Canvas.ForceUpdateCanvases();
            SetOffset(canvasRect, restPositions, 1f);
            await AnimateAsync(canvasRect, restPositions, entering: true);
            await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate);
            await work();
            // Let Start, LateUpdate and the first destination frame run while the screen is covered.
            await UniTask.NextFrame(PlayerLoopTiming.LastPostLateUpdate);
        }
        finally
        {
            try
            {
                if (overlay != null && canvasRect != null && restPositions != null)
                    await AnimateAsync(canvasRect, restPositions, entering: false);
            }
            finally
            {
                try
                {
                    if (overlay != null)
                    {
                        overlay.SetActive(false);
                        UnityEngine.Object.Destroy(overlay);
                    }
                    if (overlayScene.IsValid() && overlayScene.isLoaded)
                    {
                        AsyncOperation unload = SceneManager.UnloadSceneAsync(overlayScene);
                        if (unload != null) await unload;
                    }
                }
                finally
                {
                    SceneManager.sceneLoaded -= OnSceneLoaded;
                    foreach (EventSystem system in disabledEventSystems)
                        if (system != null) system.enabled = true;
                    IsActive = false;
                }
            }
        }
    }

    #endregion

    #region Animation

    private const float EnterDuration = .52f;
    private const float ExitDuration = .24f;
    private const float LandingProgress = .66f;
    private const float BounceScale = .16f;

    private static async UniTask AnimateAsync(RectTransform canvas, Vector2[] origin, bool entering)
    {
        double start = Time.unscaledTimeAsDouble;
        float duration = entering ? EnterDuration : ExitDuration;
        float progress;
        do
        {
            progress = Mathf.Clamp01((float)(Time.unscaledTimeAsDouble - start) / duration);
            float height;
            if (entering)
            {
                if (progress < LandingProgress)
                {
                    float fall = progress / LandingProgress;
                    height = 1f - fall * fall;
                }
                else
                {
                    float bounce = (progress - LandingProgress) / (1f - LandingProgress);
                    height = BounceScale * bounce * (1f - bounce);
                }
            }
            else
            {
                height = -progress * progress;
            }

            SetOffset(canvas, origin, height);
            if (progress < 1f) await UniTask.NextFrame();
        }
        while (progress < 1f);
    }

    private static void SetOffset(RectTransform canvas, Vector2[] origin, float height)
    {
        var offset = Vector2.up * (canvas.rect.height * height);
        for (int index = 0; index < origin.Length; index++)
            ((RectTransform)canvas.GetChild(index)).anchoredPosition = origin[index] + offset;
    }

    #endregion
}
