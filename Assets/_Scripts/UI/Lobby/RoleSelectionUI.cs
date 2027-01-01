using System;
using Server;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

public sealed class RoleSelectionUI : UIBase
{
    [Serializable]
    internal sealed class RoleCard
    {
        [SerializeField] internal Button button;
        [SerializeField] internal GameObject selectionFrame;
        [SerializeField] internal RawImage preview;
        [SerializeField] internal ushort bodySlot;
        [SerializeField] internal float moveMultiplier = 1f;
        [SerializeField] internal float throwMultiplier = 1f;
        [SerializeField] internal float incomingKnockbackMultiplier = 1f;
        [SerializeField] internal float outgoingKnockbackMultiplier = 1f;
    }

    [SerializeField] private RoleCard[] cards;
    [SerializeField] private Button backBtn;
    [SerializeField] private Button confirmBtn;
    [SerializeField] private TMP_Text status;
    [SerializeField] private GameObject previewCharacter;
    [SerializeField] private float punchKnockbackSpeed = 8f;

    private static RoleSelectionUI configuredPanel;
    private static RoleSelectionUI activePanel;
    private static int openRequest;
    private static bool opening;
    private GameObject previewRig;
    private int selectedIndex = -1;
    private static ushort pendingBodySlot;
    private Action admission;

    internal static bool BlocksInput => opening || activePanel != null;
#if WCC_ROLE_SELECTION
    internal static bool IsEnabled => true;
#else
    internal static bool IsEnabled => false;
#endif
    internal static float PunchKnockbackSpeed =>
        IsEnabled && configuredPanel != null ? configuredPanel.punchKnockbackSpeed : 0f;

    #region Unity Callbacks
    protected override void Awake()
    {
        base.Awake();
        if (IsEnabled) configuredPanel = this;
        for (int index = 0; index < cards.Length; index++)
        {
            int cardIndex = index;
            cards[index].button.onClick.AddListener(() => Select(cardIndex));
        }
        backBtn.onClick.AddListener(Close);
        confirmBtn.onClick.AddListener(Confirm);
    }

    private void OnDisable()
    {
        admission = null;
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

    internal static void RequestAdmission(Action send)
    {
        if (!IsEnabled)
        {
            send();
            return;
        }

        if (ServerManager.Instance == null || !ServerManager.Instance.IsConnected)
        {
            CompleteAdmission(false);
            return;
        }
        if (!BlocksInput && pendingBodySlot == 0) Open(send);
    }

    internal static ushort CompleteAdmission(bool succeeded)
    {
        ushort bodySlot = pendingBodySlot;
        pendingBodySlot = 0;
        return succeeded ? bodySlot : (ushort)0;
    }

    internal static void ClearRoom()
    {
        CompleteAdmission(false);
        Close();
    }

    private static async void Open(Action send)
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
            panel.admission = send;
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

    internal static RoleCard FindRole(ushort bodySlot)
    {
        if (bodySlot == 0 || configuredPanel == null) return null;
        foreach (RoleCard card in configuredPanel.cards)
            if (card.bodySlot == bodySlot) return card;
        return null;
    }

    private void ResetSelection()
    {
        Canvas canvas = GetComponent<Canvas>();
        canvas.overrideSorting = true;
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
            for (int index = 0; index < outfits.Length; index++)
                outfits[index] = CostumeMirror.CreateBodyOnlyPreviewSlots(cards[index].bodySlot);

            rig.InitializeAtlas(previewCharacter, gameObject.layer, CostumeMirror.PreviewPartNames, outfits);
            for (int index = 0; index < outfits.Length; index++)
            {
                RawImage preview = cards[index].preview;
                preview.uvRect = new Rect((float)index / outfits.Length, 0f, 1f / outfits.Length, 1f);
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
        selectedIndex = index;
        for (int card = 0; card < cards.Length; card++)
            cards[card].selectionFrame.SetActive(card == selectedIndex);
        confirmBtn.interactable = selectedIndex >= 0;
    }

    private void Confirm()
    {
        if (selectedIndex < 0 || admission == null) return;
        ushort bodySlot = cards[selectedIndex].bodySlot;
        if (FindRole(bodySlot) != cards[selectedIndex] || bodySlot > PlayerAppearanceCatalog.VariantCount("Body"))
        {
            status.text = "직업 피부색 설정을 확인해 주세요.";
            return;
        }
        pendingBodySlot = bodySlot;
        Action send = admission;
        Close();
        send();
    }

    internal static async Cysharp.Threading.Tasks.UniTask ApplyAdmittedRole(PlayerBrain player, ushort bodySlot)
    {
        try
        {
            await CostumeMirror.ApplyAndSendRoleCostume(player, bodySlot);
        }
        catch (Exception exception)
        {
            Debug.LogException(exception, player);
        }
    }
}
