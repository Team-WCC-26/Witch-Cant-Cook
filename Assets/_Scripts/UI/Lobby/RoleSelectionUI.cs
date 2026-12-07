using System;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

public sealed class RoleSelectionUI : UIBase
{
    [Serializable]
    private sealed class RoleCard
    {
        [SerializeField] internal Button button;
        [SerializeField] internal GameObject selectionFrame;
        [SerializeField] internal RawImage preview;
        [SerializeField] internal ushort bodySlot = 1;
    }

    [SerializeField] private RoleCard[] cards;
    [SerializeField] private Button backBtn;
    [SerializeField] private Button confirmBtn;
    [SerializeField] private TMP_Text status;
    [SerializeField] private GameObject previewCharacter;

    private static RoleSelectionUI activePanel;
    private static int openRequest;
    private static bool opening;
    private GameObject previewRig;
    private int selectedIndex = -1;
    private bool leaving;

    internal static bool BlocksInput => opening || activePanel != null;

    #region Unity Callbacks
    protected override void Awake()
    {
        base.Awake();
        for (int index = 0; index < cards.Length; index++)
        {
            int cardIndex = index;
            cards[index].button.onClick.AddListener(() => Select(cardIndex));
        }
        backBtn.onClick.AddListener(LeaveRoom);
        confirmBtn.onClick.AddListener(Confirm);
    }

    private void OnDisable()
    {
        if (activePanel == this) activePanel = null;
        foreach (RoleCard card in cards)
        {
            card.preview.texture = null;
            card.preview.enabled = false;
        }
        if (previewRig == null) return;
        previewRig.SetActive(false);
        Destroy(previewRig);
        previewRig = null;
    }
    #endregion

    internal static async void Open()
    {
        int request = ++openRequest;
        opening = true;
        try
        {
            RoleSelectionUI panel = await UIManager.Show<RoleSelectionUI>();
            if (request != openRequest)
            {
                if (!BlocksInput && panel != null) UIManager.Hide<RoleSelectionUI>();
                return;
            }

            activePanel = panel;
            panel.ResetSelection();
            panel.LoadPreviews();
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
        }
        finally
        {
            if (request == openRequest) opening = false;
        }
    }

    internal static void Close()
    {
        openRequest++;
        opening = false;
        if (activePanel != null) UIManager.Hide<RoleSelectionUI>();
    }

    private void ResetSelection()
    {
        Canvas canvas = GetComponent<Canvas>();
        canvas.overrideSorting = true;
        leaving = false;
        status.text = string.Empty;
        backBtn.interactable = true;
        Select(-1);
        if (EventSystem.current != null) EventSystem.current.SetSelectedGameObject(null);
    }

    private void LoadPreviews()
    {
        if (previewRig != null) return;
        try
        {
            previewRig = new GameObject("Role Preview Rig");
            SceneManager.MoveGameObjectToScene(previewRig, gameObject.scene);
            previewRig.transform.position = Vector3.up * 10000f;
            var rig = previewRig.AddComponent<MirrorPreviewRig>();
            var outfits = new ushort[cards.Length][];
            for (int index = 0; index < cards.Length; index++)
                outfits[index] = CostumeMirror.CreateBodyOnlyPreviewSlots(cards[index].bodySlot);

            rig.InitializeAtlas(previewCharacter, gameObject.layer, CostumeMirror.PreviewPartNames, outfits);
            for (int index = 0; index < cards.Length; index++)
            {
                RawImage preview = cards[index].preview;
                preview.uvRect = new Rect((float)index / cards.Length, 0f, 1f / cards.Length, 1f);
                preview.texture = rig.Texture;
                preview.enabled = true;
            }
        }
        catch (Exception exception)
        {
            Debug.LogException(exception, this);
            if (previewRig != null) Destroy(previewRig);
            previewRig = null;
            status.text = "캐릭터 미리보기를 불러오지 못했습니다.";
        }
    }

    private void Select(int index)
    {
        if (leaving) return;
        selectedIndex = index;
        for (int card = 0; card < cards.Length; card++)
            cards[card].selectionFrame.SetActive(card == selectedIndex);
        confirmBtn.interactable = selectedIndex >= 0;
    }

    private void Confirm()
    {
        if (!leaving && selectedIndex >= 0) Close();
    }

    private async void LeaveRoom()
    {
        if (leaving || RoomTitleReturn.IsRunning) return;
        leaving = true;
        backBtn.interactable = false;
        confirmBtn.interactable = false;
        status.text = string.Empty;
        try
        {
            await RoomTitleReturn.RunAsync();
        }
        catch (Exception exception)
        {
            Debug.LogException(exception);
            if (this == null || activePanel != this) return;
            leaving = false;
            backBtn.interactable = true;
            confirmBtn.interactable = selectedIndex >= 0;
            status.text = "방을 나가지 못했습니다. 다시 시도해 주세요.";
        }
    }
}
