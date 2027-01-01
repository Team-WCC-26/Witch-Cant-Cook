using System;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

public sealed class SettingsUI : UIBase
{
    private static SettingsUI current;
    private static bool pending;
    private static int closedFrame = -1;
    internal static bool BlocksInput => LoadingTransition.IsActive || pending || current != null || closedFrame == Time.frameCount;
    private Transform panel;
    private Button action;
    private GameObject actionDivider;
    private TMP_Text actionLabel;
    private Button general;
    private SettingsVoice voice;
    private GameObject menu;
    private int languageIndex;
    private readonly TMP_Text[] display = new TMP_Text[3];
    private static readonly int[] widths = { 1280, 1920, 2560 };
    private static readonly int[] rates = { 30, 60, -1 };
    private static readonly string[] modes = { "창모드", "전체화면" };
    private static readonly FullScreenMode[] screenModes = { FullScreenMode.Windowed, FullScreenMode.ExclusiveFullScreen };

    #region Window
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetState()
    {
        current = null;
        pending = false;
        closedFrame = -1;
        if (PlayerPrefs.HasKey("Settings.FPS"))
            Application.targetFrameRate = PlayerPrefs.GetInt("Settings.FPS");
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void RestoreDisplay()
    {
        if (PlayerPrefs.HasKey("Settings.Width") || PlayerPrefs.HasKey("Settings.WindowMode"))
            ApplyDisplay(PlayerPrefs.GetInt("Settings.Width", 1920),
                (FullScreenMode)PlayerPrefs.GetInt("Settings.WindowMode", (int)Screen.fullScreenMode));
    }

    private static void ApplyDisplay(int width, FullScreenMode mode)
    {
        if (Array.IndexOf(widths, width) < 0) width = 1920;
        mode = mode == FullScreenMode.Windowed ? mode :
            Application.platform == RuntimePlatform.WindowsPlayer
                ? FullScreenMode.ExclusiveFullScreen : FullScreenMode.FullScreenWindow;
        Screen.SetResolution(width, width * 9 / 16, mode);
        PlayerPrefs.SetInt("Settings.Width", width);
        PlayerPrefs.SetInt("Settings.WindowMode", (int)mode);
        PlayerPrefs.Save();
    }

    internal static void CloseForLoading() => current?.Close();

    internal static async void HandleEscape()
    {
        if (LoadingTransition.IsActive || Keyboard.current?.escapeKey.wasPressedThisFrame != true || LobbyHudUI.Confirming) return;
        if (current != null)
        {
            if (current.menu != null) current.ClearMenu();
            else current.Close();
            return;
        }
        if (pending || RoomTitleReturn.IsRunning || UIManager.Instance == null || !UIManager.Instance.HasUIParents) return;
        pending = true;
        try
        {
            await UIManager.Show<SettingsUI>();
            if (LoadingTransition.IsActive) UIManager.Hide<SettingsUI>();
        }
        catch (Exception error) { Debug.LogException(error); }
        finally { pending = false; }
    }

    protected override void Awake()
    {
        base.Awake();
        panel = transform.Find("Wooden Frame");
        general = panel.Find("General Tab").GetComponent<Button>();
        action = panel.Find("General Page/Session Action").GetComponent<Button>();
        actionDivider = panel.Find("General Page/Session Divider").gameObject;
        actionLabel = action.GetComponentInChildren<TMP_Text>(true);
        action.onClick.AddListener(SessionAction);
        panel.Find("Close Background").GetComponent<Button>().onClick.AddListener(Close);
        foreach (Button tab in panel.GetComponentsInChildren<Button>(true))
            if (tab.name.EndsWith(" Tab")) tab.onClick.AddListener(ClearMenu);
        voice = GetComponent<SettingsVoice>();
        var language = panel.Find("General Page/한국어 Field").GetComponent<Button>();
        var languageLabel = language.transform.parent.Find("한국어").GetComponent<TMP_Text>();
        string[] languages = { "한국어", "English" };
        languageIndex = GameLocalization.Language;
        languageLabel.text = languages[languageIndex];
        language.onClick.AddListener(() => Choose(language.transform, languageLabel, languages, index =>
        {
            languageIndex = index;
            GameLocalization.SelectLanguage(index);
            languageLabel.text = languages[index];
        }, languageIndex));
        Transform page = panel.Find("Display Page");
        for (int i = 0; i < display.Length; i++)
        {
            int index = i;
            display[i] = page.Find("Choice " + i).GetComponent<TMP_Text>();
            page.Find("Field " + i).GetComponent<Button>().onClick.AddListener(() => ShowDisplay(index));
        }
    }

    private void OnEnable()
    {
        current = this;
        transform.SetAsLastSibling();
        if (UnityEngine.EventSystems.EventSystem.current != null)
            UnityEngine.EventSystems.EventSystem.current.SetSelectedGameObject(null);
        general.onClick.Invoke();
        RefreshAction();
    }

    private void OnDisable()
    {
        if (current != this) return;
        current = null;
        closedFrame = Time.frameCount;
        ClearMenu();
        PlayerPrefs.Save();
    }

    private void Close() => gameObject.SetActive(false);

    private void Update()
    {
        if (RoomTitleReturn.IsRunning) { Close(); return; }
        if (action.transform.parent.gameObject.activeInHierarchy) RefreshAction();
        if (display[0].gameObject.activeInHierarchy)
        {
            display[0].text = modes[SelectedMode == FullScreenMode.Windowed ? 0 : 1];
            int width = SelectedWidth;
            display[1].SetText("{0} × {1}", width, width * 9 / 16);
            display[2].text = RateLabel(Application.targetFrameRate);
        }
        if (!voice.PageVisible && VivoxRoomVoice.Testing) voice.StopTest();
    }

    private static bool InStage => RoomHudSession.Instance.State.IsStageRunning;

    private void RefreshAction()
    {
        if (CostumeMirror.IsOpen)
        {
            action.gameObject.SetActive(true);
            actionDivider.SetActive(true);
            action.interactable = true;
            actionLabel.text = "거울 닫기";
            return;
        }
        bool stage = InStage;
        action.gameObject.SetActive(stage || LobbyHudUI.Active != null && LobbyHudUI.Active.CanReturn);
        actionLabel.text = stage ? "리스폰" : "타이틀로 돌아가기";
        if (actionDivider != null) actionDivider.SetActive(action.gameObject.activeSelf);
        action.interactable = !stage || StageRespawnController.Active != null &&
            StageRespawnController.CanOpen() && StageRespawnController.CanRespawn();
    }

    private async void SessionAction()
    {
        if (CostumeMirror.IsOpen)
        {
            var mirror = FindFirstObjectByType<CostumeMirror>();
            if (mirror != null) mirror.Close();
            Close();
            return;
        }
        if (InStage)
        {
            if (StageRespawnController.Active != null && StageRespawnController.Active.TryRespawn()) Close();
        }
        else if (LobbyHudUI.Active != null && LobbyHudUI.Active.CanReturn)
        {
            try { await RoomTitleReturn.RunAsync(); }
            catch (Exception error) { Debug.LogException(error); }
        }
    }
    #endregion

    #region Choices
    private static string RateLabel(int rate) => rate <= 0 ? "제한 없음" : rate + " FPS";

    private static FullScreenMode SelectedMode =>
        (FullScreenMode)PlayerPrefs.GetInt("Settings.WindowMode", (int)Screen.fullScreenMode);

    private static int SelectedWidth => PlayerPrefs.GetInt("Settings.Width", Screen.width);

    private void ShowDisplay(int index)
    {
        Transform anchor = display[index].transform.parent.Find("Field " + index);
        int width = SelectedWidth;
        if (index == 0)
            Choose(anchor, display[index], modes, i => ApplyDisplay(width, screenModes[i]), SelectedMode == FullScreenMode.Windowed ? 0 : 1);
        else if (index == 1)
            Choose(anchor, display[index], widths.Select(w => w + " × " + (w * 9 / 16)).ToArray(),
                i => ApplyDisplay(widths[i], SelectedMode), Array.IndexOf(widths, width));
        else Choose(anchor, display[index], rates.Select(RateLabel).ToArray(), i =>
        {
            Application.targetFrameRate = rates[i];
            PlayerPrefs.SetInt("Settings.FPS", rates[i]);
            PlayerPrefs.Save();
        }, Array.IndexOf(rates, Application.targetFrameRate));
    }

    private void ClearMenu()
    {
        if (menu != null) Destroy(menu);
        menu = null;
    }

    internal void Choose(Transform anchor, TMP_Text fieldText, string[] options, Action<int> select, int selected = -1)
    {
        ClearMenu();
        if (options.Length == 0) return;
        menu = new GameObject("Dropdown Overlay", typeof(RectTransform), typeof(Image), typeof(Button));
        var rect = (RectTransform)menu.transform;
        rect.SetParent(transform, false);
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.sizeDelta = Vector2.zero;
        menu.GetComponent<Image>().color = Color.clear;
        menu.GetComponent<Button>().onClick.AddListener(ClearMenu);

        var list = new GameObject("Dropdown", typeof(RectTransform), typeof(Image), typeof(RectMask2D), typeof(ScrollRect));
        var box = (RectTransform)list.transform;
        box.SetParent(rect, false);
        box.anchorMin = box.anchorMax = rect.pivot;
        box.pivot = new Vector2(0, 1);
        var field = (RectTransform)anchor;
        var corners = new Vector3[4];
        field.GetWorldCorners(corners);
        float height = Mathf.Min(options.Length, 5) * 36f;
        var bottom = rect.InverseTransformPoint(corners[0]);
        var top = rect.InverseTransformPoint(corners[1]);
        box.anchoredPosition = bottom.y - height >= rect.rect.yMin ? (Vector2)bottom : (Vector2)top + Vector2.up * height;
        box.sizeDelta = new Vector2(field.rect.width, height);
        var background = list.GetComponent<Image>();
        background.color = new Color32(255, 248, 233, 255);
        var outline = list.AddComponent<Outline>();
        outline.effectColor = new Color32(178, 145, 110, 255);
        outline.effectDistance = Vector2.one;
        var content = new GameObject("Options", typeof(RectTransform)).GetComponent<RectTransform>();
        content.SetParent(box, false);
        content.anchorMin = new Vector2(0, 1);
        content.anchorMax = Vector2.one;
        content.pivot = new Vector2(.5f, 1);
        content.sizeDelta = new Vector2(0, options.Length * 36f);
        var scroll = list.GetComponent<ScrollRect>();
        scroll.viewport = box;
        scroll.content = content;
        scroll.horizontal = false;
        scroll.vertical = options.Length > 5;
        scroll.movementType = ScrollRect.MovementType.Clamped;
        for (int i = 0; i < options.Length; i++)
        {
            int index = i;
            var option = new GameObject("Option", typeof(RectTransform), typeof(Image), typeof(Button));
            option.transform.SetParent(content, false);
            var image = option.GetComponent<Image>();
            var item = option.GetComponent<Button>();
            item.targetGraphic = image;
            var colors = item.colors;
            colors.normalColor = i == selected ? new Color32(253, 232, 199, 255) : new Color32(255, 248, 233, 255);
            colors.highlightedColor = new Color32(255, 222, 171, 255);
            colors.pressedColor = new Color32(247, 201, 134, 255);
            item.colors = colors;
            image.canvasRenderer.SetColor(colors.normalColor);
            var row = (RectTransform)item.transform;
            row.anchorMin = row.anchorMax = row.pivot = new Vector2(.5f, 1);
            row.sizeDelta = new Vector2(field.rect.width - 4, 34);
            row.anchoredPosition = new Vector2(0, -i * 36 - 1);
            var text = new GameObject("Label", typeof(RectTransform), typeof(TextMeshProUGUI))
                .GetComponent<TextMeshProUGUI>();
            text.transform.SetParent(row, false);
            text.rectTransform.anchorMin = Vector2.zero;
            text.rectTransform.anchorMax = Vector2.one;
            text.rectTransform.sizeDelta = Vector2.zero;
            text.rectTransform.anchoredPosition = Vector2.zero;
            text.font = fieldText.font;
            text.fontSize = fieldText.fontSize;
            text.fontStyle = fieldText.fontStyle;
            text.raycastTarget = false;
            text.enableWordWrapping = false;
            text.text = options[i];
            text.overflowMode = TextOverflowModes.Ellipsis;
            text.color = new Color32(53, 37, 31, 255);
            text.alignment = TextAlignmentOptions.MidlineLeft;
            text.margin = new Vector4(34, 0, 8, 0);
            SettingsMarquee.Bind(item.gameObject, text);
            if (i == selected)
            {
                var check = new GameObject("Check", typeof(RectTransform)).GetComponent<RectTransform>();
                check.SetParent(row, false);
                check.anchorMin = check.anchorMax = new Vector2(0, .5f);
                check.anchoredPosition = new Vector2(15, 0);
                AddCheckStroke(check, new Vector2(-3, -2), 7, -45);
                AddCheckStroke(check, new Vector2(3, 0), 12, 45);
            }
            item.onClick.RemoveAllListeners();
            item.onClick.AddListener(() => { ClearMenu(); select(index); });
        }
    }
    private static void AddCheckStroke(RectTransform parent, Vector2 position, float length, float angle)
    {
        var image = new GameObject("Stroke", typeof(RectTransform), typeof(Image)).GetComponent<Image>();
        image.transform.SetParent(parent, false);
        image.rectTransform.anchoredPosition = position;
        image.rectTransform.sizeDelta = new Vector2(length, 2);
        image.rectTransform.localRotation = Quaternion.Euler(0, 0, angle);
        image.color = new Color32(53, 37, 31, 255);
        image.raycastTarget = false;
    }
    #endregion
}
