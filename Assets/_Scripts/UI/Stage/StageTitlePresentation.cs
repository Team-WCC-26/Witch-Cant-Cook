using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.Rendering.Universal;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.UI;

internal sealed class StageTitlePresentation : MonoBehaviour
{
    private const int SlotCount = 3;
    private const int TileWidth = 160;
    private const int TileHeight = 240;
    private const float RevealInterval = 0.45f;
    private const float CameraHalfHeight = 1f;
    private const float TileWorldWidth = 2f * CameraHalfHeight * TileWidth / TileHeight;

    private sealed class Slot
    {
        internal RectTransform Root;
        internal TMP_Text Label;
        internal RawImage Portrait;
        internal Animator Character;
        internal PlayableGraph Playback;
        internal float AnimationEnd;

        internal void StopAnimation()
        {
            if (!Playback.IsValid()) return;
            Playback.Destroy();
            if (Character != null)
            {
                Character.Rebind();
                Character.Update(0f);
            }
        }
    }

    private readonly Slot[] slots = new Slot[SlotCount];
    private readonly Dictionary<string, AsyncOperationHandle<IList<AnimationClip>>> pools = new();
    private readonly List<AsyncOperationHandle> poolLocations = new();
    private readonly HashSet<string> requestedPools = new();
    private int pendingPools;
    private AsyncOperationHandle<GameObject> modelAsset;
    private StageSettlementData displayedResult;
    private TMP_Text sectionHeading;
    private Image sectionDivider;
    private GameObject previewRoot;
    private Camera previewCamera;
    private RenderTexture previewTexture;

    internal void Show(StageSettlementData result, IReadOnlyList<string> players, TMP_FontAsset font)
    {
        if (!isActiveAndEnabled || displayedResult == result) return;
        Clear();
        displayedResult = result;

        int count = Mathf.Min(result.Titles.Count, SlotCount);
        if (count == 0) return;
        ShowSectionHeading(font);

        // Capture each winner once before any asynchronous loading or reveal delays.
        var appearances = new Dictionary<string, ushort[]>();
        var playerManager = PlayerSpawnManager.Instance;
        for (int i = 0; i < count; i++)
        {
            var title = result.Titles[i];
            if (title == null) continue;
            slots[i] ??= CreateSlot(i, font);
            int playerIndex = -1;
            for (int j = 0; j < players.Count; j++)
            {
                if (players[j] != title.PlayerId) continue;
                playerIndex = j;
                break;
            }
            slots[i].Label.text = playerIndex >= 0 ? $"{title.Name}\n{playerIndex + 1}P" : title.Name;

            string id = title.PlayerId;
            if (string.IsNullOrEmpty(id) || appearances.ContainsKey(id)) continue;
            if (playerManager != null && playerManager.TryGetPlayer(id, out var player) && player.Animator != null)
                appearances.Add(id, CostumeMirror.CaptureAppearance(player.Animator));
        }

        StartCoroutine(Reveal(result, count, appearances));
    }

    private IEnumerator Reveal(StageSettlementData result, int count, Dictionary<string, ushort[]> appearances)
    {
        if (appearances.Count > 0)
        {
            modelAsset = Addressables.LoadAssetAsync<GameObject>("CostumeMirrorUI");
            yield return modelAsset;
            if (modelAsset.Status == AsyncOperationStatus.Succeeded)
            {
                var surface = modelAsset.Result.GetComponentInChildren<MirrorPreviewSurface>(true);
                if (surface != null && surface.PreviewCharacter != null)
                {
                    CreatePreview(surface.gameObject.layer);
                    for (int i = 0; i < count; i++)
                    {
                        var title = result.Titles[i];
                        if (title == null || string.IsNullOrEmpty(title.PlayerId) ||
                            !appearances.TryGetValue(title.PlayerId, out var costume))
                            continue;
                        PrepareCharacter(slots[i], i, surface.PreviewCharacter, surface.gameObject.layer, costume);

                        string poolName = title.AnimationPoolName;
                        if (slots[i].Character != null && !string.IsNullOrWhiteSpace(poolName) && requestedPools.Add(poolName))
                            StartCoroutine(LoadPool(poolName));
                    }
                    while (pendingPools > 0) yield return null;
                }
            }
        }

        if (previewCamera != null) previewCamera.enabled = true;
        for (int i = 0; i < count; i++)
        {
            var title = result.Titles[i];
            if (title == null) continue;
            Slot slot = slots[i];
            if (slot.Character != null)
            {
                slot.Character.gameObject.SetActive(true);
                slot.Character.Update(0f);
                PlayAnimation(slot, title.AnimationPoolName);
            }
            slot.Root.gameObject.SetActive(true);
            if (i + 1 < count)
            {
                float nextReveal = Time.unscaledTime + RevealInterval;
                while (Time.unscaledTime < nextReveal)
                {
                    UpdateAnimations();
                    yield return null;
                }
            }
        }

        if (previewCamera != null)
        {
            // The portrait tiles retain the last rendered idle frame.
            while (UpdateAnimations()) yield return null;
            yield return new WaitForEndOfFrame();
            previewCamera.enabled = false;
            previewRoot.SetActive(false);
        }
    }

    private IEnumerator LoadPool(string poolName)
    {
        pendingPools++;
        var locations = Addressables.LoadResourceLocationsAsync(poolName, typeof(AnimationClip));
        poolLocations.Add(locations);
        yield return locations;
        if (locations.Status == AsyncOperationStatus.Succeeded && locations.Result.Count > 0)
        {
            var clips = Addressables.LoadAssetsAsync<AnimationClip>(locations.Result, null);
            pools.Add(poolName, clips);
            yield return clips;
        }
        else
        {
            Debug.LogWarning($"[Stage Titles] No Addressable animation clips found for '{poolName}'.", this);
        }
        pendingPools--;
    }

    private void PlayAnimation(Slot slot, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !pools.TryGetValue(name, out var pool) ||
            pool.Status != AsyncOperationStatus.Succeeded || pool.Result.Count == 0) return;

        AnimationClip clip = pool.Result[Random.Range(0, pool.Result.Count)];
        if (clip == null || clip.legacy || clip.length <= 0f) return;

        slot.Playback = PlayableGraph.Create("Stage Title Animation");
        slot.Playback.SetTimeUpdateMode(DirectorUpdateMode.UnscaledGameTime);
        var playable = AnimationClipPlayable.Create(slot.Playback, clip);
        playable.SetApplyFootIK(false);
        var output = AnimationPlayableOutput.Create(slot.Playback, "Character", slot.Character);
        output.SetSourcePlayable(playable);
        slot.AnimationEnd = Time.unscaledTime + clip.length;
        slot.Playback.Play();
    }

    private bool UpdateAnimations()
    {
        bool playing = false;
        foreach (Slot slot in slots)
        {
            if (slot == null || !slot.Playback.IsValid()) continue;
            if (Time.unscaledTime >= slot.AnimationEnd) slot.StopAnimation();
            else playing = true;
        }
        return playing;
    }

    private Slot CreateSlot(int index, TMP_FontAsset font)
    {
        var root = new GameObject($"Stage Title {index + 1}", typeof(RectTransform));
        root.SetActive(false);
        root.layer = gameObject.layer;
        var rect = (RectTransform)root.transform;
        rect.SetParent(transform, false);
        rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0.5f);
        rect.anchoredPosition = new Vector2((index - 1) * 268f, 65f);
        rect.sizeDelta = new Vector2(254f, 64f);

        var card = CreateGraphic<Image>(rect, "Title Card", Vector2.zero, rect.sizeDelta);
        card.color = new Color(0.15f, 0.23f, 0.21f, 0.9f);
        var text = CreateGraphic<TextMeshProUGUI>(rect, "Title", Vector2.zero, new Vector2(230f, 58f));
        if (font != null) text.font = font;
        text.color = new Color(0.97f, 0.91f, 0.74f);
        text.alignment = TextAlignmentOptions.Center;
        text.enableAutoSizing = true;
        text.fontSizeMin = 12f;
        text.fontSizeMax = 25f;
        text.richText = false;

        var portrait = CreateGraphic<RawImage>(rect, "Character", new Vector2(0f, -157f), new Vector2(TileWidth, TileHeight));
        portrait.uvRect = new Rect((float)index / SlotCount, 0f, 1f / SlotCount, 1f);
        portrait.enabled = false;
        return new Slot { Root = rect, Label = text, Portrait = portrait };
    }

    private void ShowSectionHeading(TMP_FontAsset font)
    {
        if (sectionHeading == null)
        {
            var board = (RectTransform)transform;
            sectionHeading = CreateGraphic<TextMeshProUGUI>(board, "Title Section Heading", new Vector2(0f, 117f), new Vector2(790f, 30f));
            sectionHeading.text = "오늘의 주방 근무 기록";
            if (font != null) sectionHeading.font = font;
            sectionHeading.color = new Color(0.96f, 0.79f, 0.41f);
            sectionHeading.fontSize = 23f;
            sectionHeading.fontStyle = FontStyles.Bold;
            sectionHeading.alignment = TextAlignmentOptions.Center;

            sectionDivider = CreateGraphic<Image>(board, "Title Section Divider", new Vector2(0f, 100f), new Vector2(790f, 2f));
            sectionDivider.color = new Color(0.76f, 0.66f, 0.40f, 0.65f);
        }
        sectionHeading.gameObject.SetActive(true);
        sectionDivider.gameObject.SetActive(true);
    }

    private static T CreateGraphic<T>(RectTransform parent, string name, Vector2 position, Vector2 size)
        where T : Graphic
    {
        var child = new GameObject(name, typeof(RectTransform));
        child.layer = parent.gameObject.layer;
        var rect = (RectTransform)child.transform;
        rect.SetParent(parent, false);
        rect.anchoredPosition = position;
        rect.sizeDelta = size;
        var graphic = child.AddComponent<T>();
        graphic.raycastTarget = false;
        return graphic;
    }

    private void CreatePreview(int layer)
    {
        previewRoot = new GameObject("Settlement Character Preview");
        UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(previewRoot, gameObject.scene);
        previewRoot.transform.position = Vector3.up * 20000f;
        previewTexture = new RenderTexture(TileWidth * SlotCount, TileHeight, 24, RenderTextureFormat.ARGB32)
        {
            name = "Settlement Character Portraits"
        };

        var cameraObject = new GameObject("Portrait Camera");
        cameraObject.transform.SetParent(previewRoot.transform, false);
        cameraObject.transform.SetLocalPositionAndRotation(Vector3.forward * 5f, Quaternion.Euler(0f, 180f, 0f));
        previewCamera = cameraObject.AddComponent<Camera>();
        previewCamera.enabled = false;
        previewCamera.orthographic = true;
        previewCamera.orthographicSize = CameraHalfHeight;
        previewCamera.clearFlags = CameraClearFlags.SolidColor;
        previewCamera.backgroundColor = Color.clear;
        previewCamera.depth = -10f;
        previewCamera.cullingMask = 1 << layer;
        previewCamera.nearClipPlane = 0.1f;
        previewCamera.farClipPlane = 12f;
        previewCamera.allowHDR = false;
        previewCamera.allowMSAA = false;
        previewCamera.targetTexture = previewTexture;
        previewCamera.aspect = (float)previewTexture.width / previewTexture.height;
        var cameraData = previewCamera.GetUniversalAdditionalCameraData();
        cameraData.renderPostProcessing = false;
        cameraData.renderShadows = false;

        var lightObject = new GameObject("Portrait Light");
        lightObject.transform.SetParent(previewRoot.transform, false);
        lightObject.transform.localPosition = new Vector3(0f, 3f, 4f);
        var light = lightObject.AddComponent<Light>();
        light.type = LightType.Point;
        light.cullingMask = 1 << layer;
        light.range = 9f;
        light.intensity = 4f;
    }

    private void PrepareCharacter(Slot slot, int index, GameObject prefab, int layer, ushort[] appearance)
    {
        GameObject character = Instantiate(prefab, previewRoot.transform);
        if (!character.TryGetComponent(out Animator animator))
        {
            Destroy(character);
            return;
        }
        animator.applyRootMotion = false;
        animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        foreach (Transform child in character.GetComponentsInChildren<Transform>(true))
            child.gameObject.layer = layer;
        CostumeMirror.ApplyAppearance(animator, appearance);
        animator.Update(0f);

        Bounds? bounds = null;
        foreach (var renderer in character.GetComponentsInChildren<SkinnedMeshRenderer>())
        {
            if (!renderer.enabled || renderer.sharedMesh == null) continue;
            renderer.updateWhenOffscreen = true;
            Bounds combined = bounds ?? renderer.bounds;
            combined.Encapsulate(renderer.bounds);
            bounds = combined;
        }

        Vector3 tileCenter = new((1 - index) * TileWorldWidth, 0f, 0f);
        if (bounds.HasValue)
        {
            var modelBounds = bounds.Value;
            float fit = Mathf.Max(modelBounds.extents.y / CameraHalfHeight, modelBounds.extents.x / (TileWorldWidth * 0.5f));
            float scale = 0.84f / Mathf.Max(0.01f, fit);
            Vector3 centerOffset = modelBounds.center - character.transform.position;
            character.transform.localScale *= scale;
            tileCenter -= centerOffset * scale;
        }
        character.transform.localPosition = tileCenter;
        character.SetActive(false);
        slot.Character = animator;
        slot.Portrait.texture = previewTexture;
        slot.Portrait.enabled = true;
    }

    private void OnDisable() => Clear();

    private void Clear()
    {
        StopAllCoroutines();
        displayedResult = null;
        if (sectionHeading != null) sectionHeading.gameObject.SetActive(false);
        if (sectionDivider != null) sectionDivider.gameObject.SetActive(false);
        foreach (Slot slot in slots)
        {
            if (slot == null) continue;
            slot.StopAnimation();
            slot.Character = null;
            slot.Portrait.texture = null;
            slot.Portrait.enabled = false;
            slot.Root.gameObject.SetActive(false);
        }
        if (previewRoot != null)
        {
            previewRoot.SetActive(false);
            previewCamera.targetTexture = null;
            Destroy(previewRoot);
        }
        if (previewTexture != null) Destroy(previewTexture);
        previewRoot = null;
        previewCamera = null;
        previewTexture = null;

        foreach (var handle in pools.Values) Addressables.Release(handle);
        foreach (var handle in poolLocations) Addressables.Release(handle);
        pools.Clear();
        poolLocations.Clear();
        requestedPools.Clear();
        pendingPools = 0;
        if (modelAsset.IsValid()) Addressables.Release(modelAsset);
        modelAsset = default;
    }
}
