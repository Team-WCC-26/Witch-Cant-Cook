using System.Globalization;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;

// Keep this controller active while switching its two child/sibling canvases.
// The scroll camera frames the background. The stamp uses the overlay GraphicRaycaster.
public sealed class StageSettlementWorldUI : MonoBehaviour
{
    [SerializeField] private GameObject recipeCanvas;
    [SerializeField] private GameObject settlementCanvas;
    [SerializeField] private TMP_Text stageText;
    [SerializeField] private TMP_Text completedCountText;
    [SerializeField] private TMP_Text earnedMoneyText;
    [SerializeField] private TMP_Text goalText;
    [SerializeField] private TMP_Text outcomeText;
    [SerializeField] private TMP_Text[] confirmationTexts = new TMP_Text[2];
    [SerializeField] private TMP_Text returnHintText;
    [SerializeField] private TMP_Text issueText;
    [Header("Confirmation Stamp")]
    [SerializeField] private Button confirmButton;
    [SerializeField] private Image confirmStampImage;
    [SerializeField] private TMP_Text confirmButtonText;
    [Tooltip("임시 원형 대신 사용할 성공 도장 이미지입니다.")]
    [SerializeField] private Sprite successStamp;
    [Tooltip("임시 원형 대신 사용할 실패 도장 이미지입니다.")]
    [SerializeField] private Sprite failureStamp;
    private Canvas interactionCanvas;
    private StageSettlementCamera settlementCameraController;
    private bool screenLayoutConfigured;
    private bool forcedOverlay;
    private RenderMode modeBeforeOverlay;
    private Transform worldCanvasParent;
    private Vector3 worldCanvasScale;
    private Quaternion worldCanvasRotation;
    private Vector3 worldCanvasPosition;
    private Vector2 worldCanvasAnchorMin;
    private Vector2 worldCanvasAnchorMax;
    private Vector2 worldCanvasSize;
    private int worldCanvasSortingOrder;
    private Camera worldCanvasCamera;
    private int worldCanvasDisplay;
    private CanvasScaler overlayScaler;

    private const float DefaultWorldBoardScale = 0.002365348f;
    private const string SettlementBoardAddress = "StageSettlementWorldCanvas";

    private RoomHudSession room;
    private StageReturnFlow flow;
    private bool originalRecipeActive;
    private int loggedRun;
    private StageTitlePresentation titlePresentation;
    private static bool ensuringBoards;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetRuntimeState() => ensuringBoards = false;

    public static async UniTask EnsureLoadedBoards()
    {
        if (ensuringBoards) return;
        ensuringBoards = true;
        try
        {
            var boards = new List<StageSettlementWorldUI>(FindObjectsByType<StageSettlementWorldUI>(
                FindObjectsInactive.Include, FindObjectsSortMode.None));
            GameObject prefab = null;
            bool hasRecipeBoard = false;
            RecipeScrollView stageRecipe = null;
            foreach (RecipeScrollView recipe in FindObjectsByType<RecipeScrollView>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (recipe == null || recipe.transform.parent == null || !recipe.transform.parent.gameObject.activeInHierarchy) continue;
                if (!IsRecipeBig(recipe.transform))
                {
                    if (recipe.GetComponentInParent<StageHudUI>(true) != null)
                        stageRecipe = recipe;
                    continue;
                }
                bool created = false;
                StageSettlementWorldUI board = boards.Find(candidate => candidate != null &&
                    candidate.HasCanvas &&
                    (candidate.recipeCanvas == recipe.gameObject ||
                    (candidate.recipeCanvas == null && candidate.transform.parent == recipe.transform.parent)));
                if (board == null)
                {
                    if (prefab == null && !TryGetCachedBoard(out prefab))
                    {
                        prefab = await LoadPrefab();
                        if (recipe == null) continue;
                        // The scene may have provided a board while the Addressable was loading.
                        board = System.Array.Find(FindObjectsByType<StageSettlementWorldUI>(
                            FindObjectsInactive.Include, FindObjectsSortMode.None),
                            candidate => candidate.HasCanvas && candidate.recipeCanvas == recipe.gameObject);
                    }
                    if (board == null)
                    {
                        GameObject root = Instantiate(prefab, recipe.transform.parent, false);
                        board = root.GetComponent<StageSettlementWorldUI>();
                        if (board == null) { Destroy(root); throw new System.InvalidOperationException("Settlement prefab has no StageSettlementWorldUI."); }
                        boards.Add(board);
                        created = true;
                    }
                }
                board.BindRecipe(recipe, created);
                hasRecipeBoard = true;
            }

            if (!hasRecipeBoard && StageReturnFlow.IsSettlementActive)
            {
                StageSettlementWorldUI board = boards.Find(candidate => candidate != null &&
                    candidate.HasCanvas && IsRecipeBig(candidate.transform) &&
                    (candidate.transform.parent == null || candidate.transform.parent.gameObject.activeInHierarchy));
                if (board != null)
                {
                    if (stageRecipe != null) board.BindRecipe(stageRecipe, false);
                    else board.Activate();
                    return;
                }
                board = boards.Find(candidate => candidate != null && candidate.HasCanvas &&
                    (candidate.transform.parent == null || candidate.transform.parent.gameObject.activeInHierarchy));
                if (board == null)
                {
                    if (prefab == null && !TryGetCachedBoard(out prefab)) prefab = await LoadPrefab();
                    if (!StageReturnFlow.IsSettlementActive) return;
                    GameObject root = Instantiate(prefab);
                    board = root.GetComponent<StageSettlementWorldUI>();
                    if (board == null) { Destroy(root); throw new System.InvalidOperationException("Settlement prefab has no StageSettlementWorldUI."); }
                }
                board.ShowAsOverlay();
            }
        }
        catch (System.Exception error) { Debug.LogException(error); }
        finally { ensuringBoards = false; }
    }

    private bool HasCanvas => settlementCanvas != null && settlementCanvas.TryGetComponent(out Canvas _);

    private static bool TryGetCachedBoard(out GameObject prefab)
    {
        ResourceManager resources = ResourceManager.Instance;
        prefab = null;
        return resources != null && resources.TryGetAsset(SettlementBoardAddress, out prefab);
    }

    private static async UniTask<GameObject> LoadPrefab()
    {
        ResourceManager resources = ResourceManager.Instance;
        if (resources == null) throw new System.InvalidOperationException("Settlement board requires ResourceManager.");
        GameObject prefab = await resources.LoadAsync<GameObject>(SettlementBoardAddress);
        if (prefab == null) throw new System.InvalidOperationException("Addressable StageSettlementWorldCanvas is missing.");
        return prefab;
    }

    private void ShowAsOverlay()
    {
        Canvas canvas = settlementCanvas != null ? settlementCanvas.GetComponent<Canvas>() : null;
        if (canvas == null) throw new System.InvalidOperationException("Settlement prefab has no Canvas.");
        forcedOverlay = true;
        Activate();
    }

    private void Activate()
    {
        if (!enabled) enabled = true;
        if (!gameObject.activeSelf) gameObject.SetActive(true);
        Refresh();
    }

    private void ConfigureOverlay(Camera backgroundCamera)
    {
        if (screenLayoutConfigured) return;
        CaptureCanvasLayout();
        var rect = (RectTransform)interactionCanvas.transform;
        rect.SetParent(null, false);
        interactionCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        if (backgroundCamera != null) interactionCanvas.targetDisplay = backgroundCamera.targetDisplay;
        interactionCanvas.enabled = true;
        rect.localScale = Vector3.one;
        rect.localRotation = Quaternion.identity;
        rect.anchoredPosition3D = Vector3.zero;
        interactionCanvas.worldCamera = null;
    }

    private void CaptureCanvasLayout()
    {
        screenLayoutConfigured = true;
        var rect = (RectTransform)interactionCanvas.transform;
        worldCanvasParent = rect.parent;
        worldCanvasScale = rect.localScale;
        worldCanvasRotation = rect.localRotation;
        worldCanvasPosition = rect.anchoredPosition3D;
        worldCanvasAnchorMin = rect.anchorMin;
        worldCanvasAnchorMax = rect.anchorMax;
        worldCanvasSize = rect.sizeDelta;
        worldCanvasSortingOrder = interactionCanvas.sortingOrder;
        worldCanvasCamera = interactionCanvas.worldCamera;
        worldCanvasDisplay = interactionCanvas.targetDisplay;
        modeBeforeOverlay = interactionCanvas.renderMode;
        interactionCanvas.sortingOrder = Mathf.Max(interactionCanvas.sortingOrder, 1000);
        if (!interactionCanvas.TryGetComponent(out CanvasScaler _))
        {
            overlayScaler = interactionCanvas.gameObject.AddComponent<CanvasScaler>();
            overlayScaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            overlayScaler.referenceResolution = new Vector2(1920f, 1080f);
            overlayScaler.screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;
        }
        if (overlayScaler != null) overlayScaler.enabled = true;
    }

    private void RestoreCanvasLayout()
    {
        if (interactionCanvas == null) return;
        forcedOverlay = false;
        if (screenLayoutConfigured)
        {
            screenLayoutConfigured = false;
            interactionCanvas.renderMode = modeBeforeOverlay;
            if (overlayScaler != null) overlayScaler.enabled = false;
            var rect = (RectTransform)interactionCanvas.transform;
            rect.SetParent(worldCanvasParent, false);
            rect.localScale = worldCanvasScale;
            rect.localRotation = worldCanvasRotation;
            rect.anchorMin = worldCanvasAnchorMin;
            rect.anchorMax = worldCanvasAnchorMax;
            rect.anchoredPosition3D = worldCanvasPosition;
            rect.sizeDelta = worldCanvasSize;
            interactionCanvas.sortingOrder = worldCanvasSortingOrder;
            interactionCanvas.worldCamera = worldCanvasCamera;
            interactionCanvas.targetDisplay = worldCanvasDisplay;
        }
    }

    private static bool IsRecipeBig(Transform node)
    {
        for (Transform current = node; current != null; current = current.parent)
            if (current.name == "Recipe_Big") return true;
        return false;
    }

    private void BindRecipe(RecipeScrollView recipe, bool alignToRecipe)
    {
        if (recipeCanvas != recipe.gameObject)
        {
            recipeCanvas = recipe.gameObject;
            originalRecipeActive = recipeCanvas.activeSelf;
        }
        // Preserve the authored transform of a scene prefab instance. Only newly loaded
        // instances need an initial pose based on the recipe canvas.
        if (alignToRecipe)
        {
            transform.SetParent(recipe.transform.parent, false);
            if (transform is RectTransform destination && recipe.transform is RectTransform source)
            {
                destination.anchorMin = source.anchorMin;
                destination.anchorMax = source.anchorMax;
                destination.pivot = source.pivot;
                destination.sizeDelta = source.sizeDelta;
            }
            transform.localScale = recipe.transform.localScale;
            transform.SetPositionAndRotation(recipe.transform.position, recipe.transform.rotation);
        }
        // Scene instances can start inactive, so OnEnable has not initialized their sessions yet.
        // Keep the controller active; Refresh only toggles the child canvases.
        if (!enabled) enabled = true;
        if (!gameObject.activeSelf) gameObject.SetActive(true);
        if (isActiveAndEnabled) Refresh();
    }

    private void OnEnable()
    {
        originalRecipeActive = recipeCanvas != null && recipeCanvas.activeSelf;
        room = RoomHudSession.Instance;
        flow = StageReturnFlow.Instance;
        EnsureConfirmationControls();
        room.Changed += Refresh;
        flow.Changed += Refresh;
        Refresh();
    }

    private void OnDisable()
    {
        if (confirmButton != null) confirmButton.onClick.RemoveListener(OnConfirmClicked);
        if (room != null) room.Changed -= Refresh;
        if (flow != null) flow.Changed -= Refresh;
        if (recipeCanvas != null) recipeCanvas.SetActive(originalRecipeActive);
        if (settlementCanvas != null) settlementCanvas.SetActive(false);
        RestoreCanvasLayout();
    }

    private void OnDestroy()
    {
        if (screenLayoutConfigured && settlementCanvas != null && settlementCanvas != gameObject &&
            settlementCanvas.transform.parent == null)
            Destroy(settlementCanvas);
    }

    private void Refresh()
    {
        bool settling = flow.State.ShowsSettlement && flow.State.Settlement != null;
        bool overlay = interactionCanvas != null && interactionCanvas.renderMode == RenderMode.ScreenSpaceOverlay;
        bool visible = settling && interactionCanvas != null &&
            (forcedOverlay || overlay || IsRecipeBig(transform));
        if (recipeCanvas != null) recipeCanvas.SetActive(!settling && originalRecipeActive);
        if (settlementCanvas != null) settlementCanvas.SetActive(visible);
        if (!visible)
        {
            RestoreCanvasLayout();
            return;
        }

        if (!screenLayoutConfigured)
        {
            Camera background = null;
            if (!forcedOverlay && interactionCanvas.renderMode == RenderMode.WorldSpace)
            {
                if (transform.localScale == Vector3.one && interactionCanvas.transform.localScale == Vector3.one)
                    transform.localScale = Vector3.one * DefaultWorldBoardScale;
                if (settlementCameraController == null)
                    settlementCameraController = StageSettlementCamera.EnsureForScroll(
                        interactionCanvas.transform as RectTransform);
                if (settlementCameraController != null && settlementCameraController.TryShow(interactionCanvas))
                    background = settlementCameraController.RenderingCamera;
            }
            ConfigureOverlay(background);
        }
        StageSettlementData result = flow.State.Settlement;
        if (loggedRun != result.RunNumber)
        {
            loggedRun = result.RunNumber;
            Debug.Log($"[Settlement Board] stage={result.StageNumber}, run={result.RunNumber}, mode={interactionCanvas?.renderMode}, visible={settlementCanvas != null && settlementCanvas.activeInHierarchy}", this);
        }
        if (stageText != null) stageText.text = $"STAGE {result.StageNumber}";
        if (completedCountText != null) completedCountText.text = result.CompletedDishCount.ToString("00", CultureInfo.InvariantCulture);
        if (earnedMoneyText != null) earnedMoneyText.text = Format(result.EarnedMoney);
        if (goalText != null) goalText.text = result.Goal.HasValue
            ? $"{Format(result.Goal.Value)}콩 벌기 ({Format(result.EarnedMoney)}/{Format(result.Goal.Value)})"
            : $"목표 금액 미확인 · 획득 {Format(result.EarnedMoney)}콩";
        if (outcomeText != null)
        {
            outcomeText.text = result.IsSuccess ? "목표 달성" : "목표 미달성";
            outcomeText.color = result.IsSuccess ? new Color(.5f, .87f, .66f) : new Color(1f, .58f, .49f);
        }

        for (int i = 0; i < confirmationTexts.Length; i++)
        {
            TMP_Text text = confirmationTexts[i];
            if (text == null) continue;
            if (i >= room.Lobby.Players.Count) { text.text = $"{i + 1}P\n참가자 없음"; continue; }
            string id = room.Lobby.Players[i];
            bool local = id == room.Lobby.LocalPlayerId;
            string state = flow.HasResultConfirmation(id) ? "확인 전송됨" :
                local ? (flow.IsConfirming ? "확인 전송 중" : "확인 전") : "확인 정보 대기";
            text.text = $"{i + 1}P{(local ? " (나)" : "")}\n{state}";
        }
        if (returnHintText != null) returnHintText.text = flow.State.Phase switch
        {
            StageReturnPhase.Returning => "로비로 이동 중",
            StageReturnPhase.WaitingForServer => "다른 플레이어 응답 대기 중..",
            _ => "도장을 클릭하여 확인\n두 플레이어 모두 확인하면 로비로 복귀합니다."
        };
        if (settlementCanvas != null && (titlePresentation != null || result.Titles.Count > 0))
        {
            if (titlePresentation == null)
                titlePresentation = settlementCanvas.AddComponent<StageTitlePresentation>();
            titlePresentation.Show(result, room.Lobby.Players, outcomeText != null ? outcomeText.font : null);
        }
        RefreshConfirmationStamp(result);
        if (issueText != null) issueText.text = flow.ConfirmationIssue ?? string.Empty;
    }

    private void EnsureConfirmationControls()
    {
        if (settlementCanvas == null) return;
        interactionCanvas = settlementCanvas.GetComponent<Canvas>();
        if (interactionCanvas != null)
        {
            GraphicRaycaster raycaster = interactionCanvas.GetComponent<GraphicRaycaster>();
            if (raycaster == null) raycaster = interactionCanvas.gameObject.AddComponent<GraphicRaycaster>();
            raycaster.blockingObjects = GraphicRaycaster.BlockingObjects.None;
        }
        CanvasGroup group = settlementCanvas.GetComponent<CanvasGroup>();
        if (group != null) { group.interactable = true; group.blocksRaycasts = true; }

        // Older multiplayer scene snapshots may not contain the new prefab child yet.
        if (confirmButton == null)
        {
            Transform existing = settlementCanvas.transform.Find("Confirmation Stamp");
            if (existing != null) confirmButton = existing.GetComponent<Button>();
            if (confirmButton == null)
            {
                var stamp = new GameObject("Confirmation Stamp", typeof(RectTransform), typeof(CanvasRenderer), typeof(SettlementStampImage), typeof(Button));
                stamp.layer = settlementCanvas.layer;
                RectTransform rect = stamp.GetComponent<RectTransform>();
                rect.SetParent(settlementCanvas.transform, false);
                confirmButton = stamp.GetComponent<Button>();
                confirmStampImage = stamp.GetComponent<SettlementStampImage>();
            }
        }
        if (confirmStampImage == null) confirmStampImage = confirmButton.GetComponent<Image>();
        if (confirmStampImage != null)
        {
            confirmStampImage.raycastTarget = true;
            confirmStampImage.color = new Color(0.9f, 0.9f, 0.86f, 1f);
            confirmStampImage.preserveAspect = true;
            confirmButton.targetGraphic = confirmStampImage;
        }
        if (confirmButtonText == null)
        {
            confirmButtonText = confirmButton.GetComponentInChildren<TMP_Text>(true);
            if (confirmButtonText == null)
            {
                var label = new GameObject("Label", typeof(RectTransform), typeof(CanvasRenderer), typeof(TextMeshProUGUI));
                label.layer = settlementCanvas.layer;
                RectTransform rect = label.GetComponent<RectTransform>();
                rect.SetParent(confirmButton.transform, false);
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = new Vector2(12f, 12f);
                rect.offsetMax = new Vector2(-12f, -12f);
                confirmButtonText = label.GetComponent<TextMeshProUGUI>();
                confirmButtonText.font = returnHintText != null ? returnHintText.font : TMP_Settings.defaultFontAsset;
            }
        }
        confirmButtonText.raycastTarget = false;
        confirmButtonText.fontSize = 24f;
        confirmButtonText.color = new Color(0.15f, 0.19f, 0.16f, 1f);
        confirmButtonText.alignment = TextAlignmentOptions.Center;
        ColorBlock colors = confirmButton.colors;
        colors.normalColor = Color.white;
        colors.highlightedColor = new Color(1f, 0.94f, 0.77f, 1f);
        colors.pressedColor = new Color(0.85f, 0.73f, 0.45f, 1f);
        colors.disabledColor = new Color(0.65f, 0.65f, 0.65f, 0.8f);
        confirmButton.colors = colors;
        confirmButton.navigation = new Navigation { mode = Navigation.Mode.None };
        confirmButton.onClick.RemoveListener(OnConfirmClicked);
        confirmButton.onClick.AddListener(OnConfirmClicked);

        ArrangeSettlementContent();
        for (int i = 0; i < confirmationTexts.Length; i++)
        {
            TMP_Text text = confirmationTexts[i];
            if (text == null) continue;
            text.enableAutoSizing = true;
            text.fontSizeMin = 12f;
            text.fontSizeMax = 18f;
            text.raycastTarget = false;
        }
        foreach (string cardName in new[] { "Player 1 Card", "Player 2 Card" })
        {
            Transform card = settlementCanvas.transform.Find(cardName);
            if (card != null) card.gameObject.SetActive(false);
        }
        if (returnHintText != null)
        {
            returnHintText.alignment = TextAlignmentOptions.Center;
            returnHintText.enableAutoSizing = true;
            returnHintText.fontSizeMin = 11f;
            returnHintText.fontSizeMax = 16f;
            returnHintText.raycastTarget = false;
        }
        if (issueText != null)
        {
            issueText.fontSizeMax = 18f;
            issueText.fontSizeMin = 12f;
            issueText.raycastTarget = false;
        }
        if (EventSystem.current == null && FindFirstObjectByType<EventSystem>() == null)
        {
            var events = new GameObject("Settlement EventSystem", typeof(EventSystem), typeof(InputSystemUIInputModule));
            events.GetComponent<InputSystemUIInputModule>().AssignDefaultActions();
        }
    }

    private void ArrangeSettlementContent()
    {
        // Keep the same layout on the world board and on the fallback overlay.
        Transform board = settlementCanvas.transform;
        Place(board.Find("Header Line") as RectTransform, 0f, 254f, 790f, 2f);
        Place(board.Find("Completed Card") as RectTransform, -202f, 191f, 384f, 106f);
        Place(board.Find("Earnings Card") as RectTransform, 202f, 191f, 384f, 106f);
        Place(board.Find("Completed Label") as RectTransform, -202f, 217f, 360f, 32f);
        Place(board.Find("Earnings Label") as RectTransform, 202f, 217f, 360f, 32f);
        Place(completedCountText?.rectTransform, -202f, 170f, 360f, 56f);
        Place(earnedMoneyText?.rectTransform, 202f, 170f, 360f, 56f);

        var goalHeading = board.Find("Goal Heading") as RectTransform;
        if (goalHeading != null && goalHeading.TryGetComponent(out TMP_Text heading))
            heading.alignment = TextAlignmentOptions.MidlineLeft;
        Place(goalHeading, -152f, -222f, 486f, 38f);
        Place(board.Find("Footer Line") as RectTransform, -152f, -248f, 486f, 2f);
        Place(goalText?.rectTransform, -152f, -276f, 486f, 44f);
        Place(outcomeText?.rectTransform, -152f, -318f, 486f, 38f);
        if (goalText != null) goalText.alignment = TextAlignmentOptions.MidlineLeft;
        if (outcomeText != null) outcomeText.alignment = TextAlignmentOptions.MidlineLeft;
        Place(issueText?.rectTransform, -152f, -367f, 486f, 40f);

        Place(confirmButton.transform as RectTransform, 277f, -273f, 156f, 156f);
        for (int i = 0; i < confirmationTexts.Length; i++)
            Place(confirmationTexts[i]?.rectTransform, 214f + 126f * i, -358f, 118f, 32f);
        Place(returnHintText?.rectTransform, 277f, -386f, 238f, 32f);
    }

    private static void Place(RectTransform rect, float x, float y, float width, float height)
    {
        if (rect == null) return;
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
        rect.anchoredPosition = new Vector2(x, y);
        rect.sizeDelta = new Vector2(width, height);
    }

    private void OnConfirmClicked()
    {
        if (flow != null && flow.CanConfirmResult) flow.ConfirmResult();
    }

    private void RefreshConfirmationStamp(StageSettlementData result)
    {
        if (confirmButton == null) return;
        confirmButton.interactable = flow.CanConfirmResult;
        Sprite stamp = result.IsSuccess ? successStamp : failureStamp;
        if (confirmStampImage != null)
        {
            confirmStampImage.sprite = stamp;
            confirmStampImage.color = stamp != null ? Color.white : new Color(0.9f, 0.9f, 0.86f, 1f);
        }
        if (confirmButtonText == null) return;
        confirmButtonText.text = flow.State.Phase switch
        {
            StageReturnPhase.Returning => "복귀 중",
            StageReturnPhase.WaitingForServer => flow.IsConfirming ? "확인 전송 중" : "확인 완료",
            _ => stamp != null ? string.Empty : result.IsSuccess ? "성공\n클릭하여 확인" : "실패\n클릭하여 확인"
        };
    }

    private static string Format(int value) => value.ToString("N0", CultureInfo.InvariantCulture);
}

