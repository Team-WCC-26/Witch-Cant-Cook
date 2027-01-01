using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

[ExecuteAlways]
[RequireComponent(typeof(RectTransform))]
[DisallowMultipleComponent]
public sealed class FeatureRevealPopup : MonoBehaviour
{
    [SerializeField] private RectTransform referenceLayout;
    [SerializeField] private Image instructionImage;
    [SerializeField] private Button confirmButton;
    private DrivenRectTransformTracker layoutTracker;
    private TMP_Text confirmLabel;
    private string confirmText;
    private TMP_Text caption;

    internal bool IsConfigured => instructionImage != null && confirmButton != null;

    private void OnEnable()
    {
        if (referenceLayout == null) return;
        layoutTracker.Add(this, referenceLayout, DrivenTransformProperties.Scale);
        FitReferenceLayout();
    }

    private void OnDisable() => layoutTracker.Clear();

    private void OnRectTransformDimensionsChange() => FitReferenceLayout();

    private void FitReferenceLayout()
    {
        if (!isActiveAndEnabled || referenceLayout == null) return;

        Vector2 viewportSize = ((RectTransform)transform).rect.size;
        Vector2 layoutSize = referenceLayout.rect.size;
        if (viewportSize.x <= 0f || viewportSize.y <= 0f || layoutSize.x <= 0f || layoutSize.y <= 0f) return;

        float scale = Mathf.Min(viewportSize.x / layoutSize.x, viewportSize.y / layoutSize.y);
        Vector3 fittedScale = Vector3.one * scale;
        if (referenceLayout.localScale != fittedScale) referenceLayout.localScale = fittedScale;
    }

    internal void Bind(Action onConfirm)
    {
        confirmLabel = confirmButton.GetComponentInChildren<TMP_Text>(true);
        if (confirmLabel != null) confirmText = confirmLabel.text;
        confirmButton.onClick.AddListener(() => onConfirm());
    }

    internal void Show(Sprite image)
    {
        SetWaiting(false);
        instructionImage.sprite = image;
        instructionImage.enabled = image != null;
        gameObject.SetActive(true);
    }

    private void LateUpdate()
    {
        if (!Application.isPlaying || instructionImage == null) return;
        string text = instructionImage.sprite == null ? string.Empty :
            GameLocalization.DisplayKey("tutorial." + instructionImage.sprite.name);
        if (text.Length == 0)
        {
            if (caption != null) caption.transform.parent.gameObject.SetActive(false);
            return;
        }

        if (caption == null && confirmLabel != null)
        {
            var background = new GameObject("Tutorial Caption", typeof(RectTransform), typeof(Image));
            background.transform.SetParent(instructionImage.transform, false);
            var rect = (RectTransform)background.transform;
            rect.anchorMin = new Vector2(.03f, .02f);
            rect.anchorMax = new Vector2(.97f, .2f);
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            var image = background.GetComponent<Image>();
            image.color = new Color32(58, 37, 28, 255);
            image.raycastTarget = false;

            caption = new GameObject("Text", typeof(RectTransform), typeof(TextMeshProUGUI))
                .GetComponent<TextMeshProUGUI>();
            caption.transform.SetParent(rect, false);
            caption.rectTransform.anchorMin = Vector2.zero;
            caption.rectTransform.anchorMax = Vector2.one;
            caption.rectTransform.offsetMin = new Vector2(14, 5);
            caption.rectTransform.offsetMax = new Vector2(-14, -5);
            caption.font = confirmLabel.font;
            caption.fontSize = confirmLabel.fontSize;
            caption.fontSizeMin = 12;
            caption.fontSizeMax = confirmLabel.fontSize;
            caption.enableAutoSizing = true;
            caption.alignment = TextAlignmentOptions.Center;
            caption.raycastTarget = false;
        }
        if (caption == null) return;
        caption.transform.parent.gameObject.SetActive(true);
        caption.gameObject.SetActive(true);
        caption.text = text;
    }

    internal void SetWaiting(bool waiting)
    {
        confirmButton.interactable = !waiting;
        if (confirmLabel != null)
            confirmLabel.text = waiting ? "상대의 응답을 기다리는 중.." : confirmText;
    }
}
