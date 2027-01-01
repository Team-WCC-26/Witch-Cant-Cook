using TMPro;
using UnityEngine;
using UnityEngine.UI;

[ExecuteAlways]
[RequireComponent(typeof(Image))]
public sealed class LoadingPatternMotion : BaseMeshEffect
{
    #region Settings

    [SerializeField] private bool scrollEnabled = true;
    [SerializeField] private float directionDegrees = 20.556f;
    [SerializeField] private float speed = 36.911f;
    [SerializeField] private TextMeshProUGUI label;

    private const int DotCount = 3;
    private const double DotInterval = 0.4;
    private const double WaveInterval = 2.7;
    private const float LetterDelay = 0.065f;
    private const float BounceDuration = 0.52f;
    private const float BounceHeight = 17f;

    #endregion

    #region Animation

    private Vector2 offset;
    private double startedAt;
    private double elapsed;
    private bool animate;

    protected override void OnEnable()
    {
        base.OnEnable();
        if (label != null)
            label.OnPreRenderText += AnimateLetters;

        if (Application.IsPlaying(gameObject))
            StartMotion(Time.unscaledTimeAsDouble);
    }

    protected override void OnDisable()
    {
#if UNITY_EDITOR
        UnityEditor.EditorApplication.update -= UpdatePreview;
#endif
        StopMotion();
        if (label != null)
            label.OnPreRenderText -= AnimateLetters;

        base.OnDisable();
    }

    private void Update()
    {
        if (!Application.IsPlaying(gameObject))
            return;

        if (animate)
            UpdateMotion(Time.unscaledTimeAsDouble);
        else
            StartMotion(Time.unscaledTimeAsDouble);
    }

    private void StartMotion(double now)
    {
        startedAt = now;
        elapsed = 0;
        animate = true;
        if (label != null)
            label.ForceMeshUpdate();
    }

    private void StopMotion()
    {
        animate = false;
        SetOffset(Vector2.zero);
        if (label != null)
            label.SetVerticesDirty();
    }

    private void UpdateMotion(double now)
    {
        double previousElapsed = elapsed;
        elapsed = now - startedAt;
        AdvanceScroll((float)(elapsed - previousElapsed));

        if (label == null)
            return;

        double waveEnd = Mathf.Max(0, label.textInfo.characterCount - 1) * LetterDelay + BounceDuration;
        // Rebuild on the first resting frame as well so the last raised letter returns to its baseline.
        if (elapsed % WaveInterval < waveEnd || previousElapsed % WaveInterval < waveEnd ||
            GetVisibleDotCount(elapsed) != GetVisibleDotCount(previousElapsed))
            label.ForceMeshUpdate();
    }

    private void AdvanceScroll(float deltaTime)
    {
        if (!scrollEnabled || speed <= 0f || deltaTime <= 0f)
            return;

        Sprite sprite = ((Image)graphic).sprite;
        if (sprite == null)
            return;

        float radians = directionDegrees * Mathf.Deg2Rad;
        float distance = speed * deltaTime;
        Vector2 size = sprite.rect.size;

        // UVs move opposite the pattern, and screen-down corresponds to decreasing texture Y.
        float x = offset.x - Mathf.Cos(radians) * distance / size.x;
        float y = offset.y + Mathf.Sin(radians) * distance / size.y;
        SetOffset(new Vector2(Mathf.Repeat(x, 1f), Mathf.Repeat(y, 1f)));
    }

    private void SetOffset(Vector2 uvOffset)
    {
        offset = uvOffset;
        graphic.SetVerticesDirty();
    }

    /// <summary>Applies the animated UV offset to the pattern mesh.</summary>
    public override void ModifyMesh(VertexHelper vertices)
    {
        if (!IsActive())
            return;

        UIVertex vertex = default;
        for (int index = 0; index < vertices.currentVertCount; index++)
        {
            vertices.PopulateUIVertex(ref vertex, index);
            vertex.uv0.x += offset.x;
            vertex.uv0.y += offset.y;
            vertices.SetUIVertex(vertex, index);
        }
    }

    private static int GetVisibleDotCount(double time) => 1 + (int)(time / DotInterval % DotCount);

    private void AnimateLetters(TMP_TextInfo textInfo)
    {
        if (!animate)
            return;

        int dots = GetVisibleDotCount(elapsed);
        float waveTime = (float)(elapsed % WaveInterval);

        for (int index = 0; index < textInfo.characterCount; index++)
        {
            TMP_CharacterInfo character = textInfo.characterInfo[index];
            if (!character.isVisible)
                continue;

            TMP_MeshInfo mesh = textInfo.meshInfo[character.materialReferenceIndex];
            float progress = (waveTime - index * LetterDelay) / BounceDuration;
            float height = 0f;
            if (progress > 0f && progress < 1f)
            {
                const float landing = 0.68f;
                height = progress < landing
                    ? BounceHeight * Mathf.Sin(Mathf.PI * progress / landing)
                    : BounceHeight * 0.24f * Mathf.Sin(Mathf.PI * (progress - landing) / (1f - landing));
            }

            int dotIndex = index - (textInfo.characterCount - DotCount);
            bool hiddenDot = character.character == '.' && dotIndex >= dots;
            for (int corner = character.vertexIndex; corner < character.vertexIndex + 4; corner++)
            {
                mesh.vertices[corner].y += height;
                if (hiddenDot)
                    mesh.colors32[corner].a = 0;
            }
        }
    }

#if UNITY_EDITOR
    protected override void OnValidate()
    {
        directionDegrees = Mathf.Clamp(directionDegrees, 0f, 360f);
        speed = Mathf.Max(0f, speed);
        base.OnValidate();
    }
#endif

    #endregion

#if UNITY_EDITOR
    #region Editor Preview

    /// <summary>Reports whether the edit-mode preview is running.</summary>
    public bool IsPreviewing => animate && !Application.IsPlaying(gameObject);

    /// <summary>Starts or stops the pattern and label preview together.</summary>
    public void TogglePreview()
    {
        if (!isActiveAndEnabled || UnityEditor.EditorApplication.isPlayingOrWillChangePlaymode ||
            UnityEditor.EditorUtility.IsPersistent(this))
            return;

        if (animate)
        {
            UnityEditor.EditorApplication.update -= UpdatePreview;
            StopMotion();
            if (label != null)
                label.ForceMeshUpdate();
        }
        else
        {
            StartMotion(UnityEditor.EditorApplication.timeSinceStartup);
            UnityEditor.EditorApplication.update += UpdatePreview;
        }

        UnityEditor.SceneView.RepaintAll();
    }

    private void UpdatePreview()
    {
        if (UnityEditor.EditorApplication.isPlayingOrWillChangePlaymode)
        {
            UnityEditor.EditorApplication.update -= UpdatePreview;
            StopMotion();
            return;
        }

        UpdateMotion(UnityEditor.EditorApplication.timeSinceStartup);
        UnityEditor.SceneView.RepaintAll();
    }

    #endregion
#endif
}
