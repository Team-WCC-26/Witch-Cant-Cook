using System.Collections;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

internal sealed class SettingsMarquee : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
{
    private TMP_Text label;
    private Coroutine motion;
    private GameObject viewport;

    internal static void Bind(GameObject target, TMP_Text label)
    {
        target.AddComponent<SettingsMarquee>().label = label;
    }

    void IPointerEnterHandler.OnPointerEnter(PointerEventData eventData)
    {
        Stop();
        string displayed = GameLocalization.Display(label.text);
        var margin = label.margin;
        float width = label.rectTransform.rect.width - margin.x - margin.z;
        float overflow = label.GetPreferredValues(displayed, Mathf.Infinity, Mathf.Infinity).x - width;
        if (width <= 0 || overflow <= 1) return;

        viewport = new GameObject("Marquee Viewport", typeof(RectTransform), typeof(RectMask2D));
        var mask = (RectTransform)viewport.transform;
        mask.SetParent(label.transform, false);
        mask.anchorMin = Vector2.zero;
        mask.anchorMax = Vector2.one;
        mask.offsetMin = new Vector2(margin.x, 0);
        mask.offsetMax = new Vector2(-margin.z, 0);

        var text = new GameObject("Scrolling Text", typeof(RectTransform), typeof(TextMeshProUGUI))
            .GetComponent<TextMeshProUGUI>();
        text.transform.SetParent(mask, false);
        text.font = label.font;
        text.fontSharedMaterial = label.fontSharedMaterial;
        text.fontSize = label.fontSize;
        text.fontStyle = label.fontStyle;
        text.color = label.color;
        text.alignment = TextAlignmentOptions.MidlineLeft;
        text.enableWordWrapping = false;
        text.raycastTarget = false;
        text.text = displayed;
        var rect = text.rectTransform;
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = new Vector2(0, 1);
        rect.pivot = new Vector2(0, .5f);
        rect.sizeDelta = new Vector2(width + overflow + 1, 0);
        rect.anchoredPosition = Vector2.zero;
        text.ForceMeshUpdate();
        float distance = Mathf.Max(0, text.textBounds.max.x - width);
        label.enabled = false;
        motion = StartCoroutine(Animate(rect, distance));
    }

    private IEnumerator Animate(RectTransform text, float distance)
    {
        float duration = Mathf.Max(.4f, distance / 75f);
        while (true)
        {
            yield return new WaitForSecondsRealtime(.35f);
            for (float time = 0; time < duration; time += Time.unscaledDeltaTime)
            {
                text.anchoredPosition = Vector2.left * Mathf.SmoothStep(0, distance, time / duration);
                yield return null;
            }
            text.anchoredPosition = Vector2.left * distance;
            yield return new WaitForSecondsRealtime(.75f);
            for (float time = 0; time < duration; time += Time.unscaledDeltaTime)
            {
                text.anchoredPosition = Vector2.left * Mathf.SmoothStep(distance, 0, time / duration);
                yield return null;
            }
            text.anchoredPosition = Vector2.zero;
        }
    }

    void IPointerExitHandler.OnPointerExit(PointerEventData eventData) => Stop();
    private void OnDisable() => Stop();

    private void Stop()
    {
        if (motion != null) StopCoroutine(motion);
        motion = null;
        if (viewport != null)
        {
            viewport.SetActive(false);
            Destroy(viewport);
            viewport = null;
        }
        if (label != null) label.enabled = true;
    }
}
