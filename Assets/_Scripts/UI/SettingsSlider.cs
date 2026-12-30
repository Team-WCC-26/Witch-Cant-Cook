using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;

internal sealed class SettingsSlider : MonoBehaviour, IPointerDownHandler, IDragHandler, IPointerUpHandler
{
    [SerializeField] private GameSettings.Option option;
    [SerializeField] private RectTransform track;
    [SerializeField] private RectTransform fill;
    [SerializeField] private RectTransform handle;
    [SerializeField] private TMP_Text valueLabel;
    [SerializeField] private TMP_Text hint;

    private bool IsLook => option == GameSettings.Option.Sensitivity;

    private void OnEnable() => Refresh();
    private void OnDisable() => hint.transform.parent.gameObject.SetActive(false);

    void IPointerDownHandler.OnPointerDown(PointerEventData data)
    {
        if (data.button != PointerEventData.InputButton.Left) return;
        hint.transform.parent.gameObject.SetActive(true);
        Move(data);
    }

    void IDragHandler.OnDrag(PointerEventData data)
    {
        if (data.button == PointerEventData.InputButton.Left) Move(data);
    }

    void IPointerUpHandler.OnPointerUp(PointerEventData data) =>
        hint.transform.parent.gameObject.SetActive(false);

    private void Move(PointerEventData data)
    {
        if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(track, data.position,
            data.pressEventCamera, out Vector2 point)) return;
        float t = Mathf.InverseLerp(track.rect.xMin, track.rect.xMax, point.x);
        float steps = IsLook ? (t <= .5f ? 5 + 30 * t : 20 + 120 * (t - .5f)) : 100 * t;
        GameSettings.Set(option, Mathf.RoundToInt(steps));
        Refresh();
    }

    private void Refresh()
    {
        int value = GameSettings.Get(option);
        float t = IsLook ? (value <= 20 ? (value - 5) / 30f : .5f + (value - 20) / 120f) : value / 100f;
        float width = t * track.rect.width;
        fill.sizeDelta = new Vector2(width, fill.sizeDelta.y);
        handle.anchoredPosition = track.anchoredPosition + new Vector2(width - 8, 4);
        ((RectTransform)hint.transform.parent).anchoredPosition = handle.anchoredPosition + new Vector2(-32, 40);
        valueLabel.text = hint.text = IsLook ? (value / 20m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "×" : value + "%";
    }
}
