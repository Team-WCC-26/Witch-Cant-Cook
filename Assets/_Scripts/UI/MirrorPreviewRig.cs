using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.Rendering.Universal;

internal sealed class MirrorPreviewRig : MonoBehaviour
{
    private Animator previewAnimator;
    private PlayerAppearanceCatalog.SlotBinding slotBinding;
    internal RenderTexture Texture { get; private set; }

    private Camera previewCam;
    private SkinnedMeshRenderer[] renderers;
    private Transform[] atlasCharacters;
    private SkinnedMeshRenderer[][] atlasRenderers;
    private bool needsFraming;
    private AsyncOperationHandle<GameObject> assetLifetime;

    #region Unity Callbacks
    private void LateUpdate()
    {
        if (!needsFraming) return;
        needsFraming = false;
        if (atlasCharacters != null)
        {
            FrameAtlas();
            return;
        }
        Bounds bounds = default;
        bool hasBounds = false;
        foreach (SkinnedMeshRenderer renderer in renderers)
        {
            if (!renderer.enabled || !renderer.gameObject.activeInHierarchy || renderer.sharedMesh == null) continue;
            if (hasBounds) bounds.Encapsulate(renderer.bounds);
            else bounds = renderer.bounds;
            hasBounds = true;
        }
        if (!hasBounds) return;

        previewCam.transform.position = bounds.center + Vector3.forward * (bounds.extents.z + 3f);
        previewCam.orthographicSize = Mathf.Max(bounds.extents.y, bounds.extents.x / previewCam.aspect) * 1.23f;
        previewCam.farClipPlane = bounds.size.z + 6f;
    }

    private void OnDestroy()
    {
        if (previewCam != null) previewCam.targetTexture = null;
        if (Texture != null) Destroy(Texture);
        if (assetLifetime.IsValid()) Addressables.Release(assetLifetime);
    }
    #endregion

    internal void Initialize(GameObject characterPrefab, int layer)
    {
        assetLifetime = Addressables.LoadAssetAsync<GameObject>("CostumeMirrorUI");
        GameObject character = CreateCharacter(characterPrefab, layer, out renderers);
        previewAnimator = character.GetComponent<Animator>();
        InitializeCamera(layer, 592, 940);
        Reframe();
    }

    internal void InitializeAtlas(GameObject characterPrefab, int layer, string[] parts, ushort[][] outfits)
    {
        atlasCharacters = new Transform[outfits.Length];
        atlasRenderers = new SkinnedMeshRenderer[outfits.Length][];
        for (int index = 0; index < outfits.Length; index++)
        {
            GameObject character = CreateCharacter(characterPrefab, layer, out atlasRenderers[index]);
            atlasCharacters[index] = character.transform;
            PlayerAppearanceCatalog.ApplySlots(character.GetComponent<Animator>(), parts, outfits[index]);
        }
        InitializeCamera(layer, 480 * outfits.Length, 640);
        FrameAtlas();
        Reframe();
    }

    private GameObject CreateCharacter(GameObject prefab, int layer, out SkinnedMeshRenderer[] meshes)
    {
        GameObject character = Instantiate(prefab, transform);
        meshes = character.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        foreach (SkinnedMeshRenderer renderer in meshes) renderer.updateWhenOffscreen = true;
        foreach (Transform part in character.GetComponentsInChildren<Transform>(true))
            part.gameObject.layer = layer;
        return character;
    }

    private void InitializeCamera(int layer, int width, int height)
    {
        Texture = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32)
        {
            name = "Costume Mirror Preview"
        };
        var cameraObj = new GameObject("Preview Camera");
        cameraObj.transform.SetParent(transform, false);
        cameraObj.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
        previewCam = cameraObj.AddComponent<Camera>();
        previewCam.orthographic = true;
        previewCam.aspect = (float)width / height;
        previewCam.clearFlags = CameraClearFlags.SolidColor;
        previewCam.backgroundColor = Color.clear;
        previewCam.cullingMask = 1 << layer;
        previewCam.allowHDR = false;
        previewCam.allowMSAA = false;
        previewCam.targetTexture = Texture;
        UniversalAdditionalCameraData cameraData = previewCam.GetUniversalAdditionalCameraData();
        cameraData.renderPostProcessing = false;
        cameraData.renderShadows = false;

        var lightObj = new GameObject("Preview Light");
        lightObj.transform.SetParent(transform, false);
        lightObj.transform.localPosition = new Vector3(0f, 3f, 2f);
        Light light = lightObj.AddComponent<Light>();
        light.type = LightType.Point;
        light.cullingMask = 1 << layer;
        light.range = 10f;
        light.intensity = 4f;
    }

    private void FrameAtlas()
    {
        float panelAspect = previewCam.aspect / atlasCharacters.Length;
        float halfHeight = 0.5f;
        float halfDepth = 0f;
        var bounds = new Bounds[atlasCharacters.Length];
        for (int index = 0; index < atlasRenderers.Length; index++)
        {
            bounds[index] = new Bounds(atlasCharacters[index].position, Vector3.zero);
            bool hasBounds = false;
            foreach (SkinnedMeshRenderer renderer in atlasRenderers[index])
            {
                if (!renderer.enabled || !renderer.gameObject.activeInHierarchy || renderer.sharedMesh == null) continue;
                if (hasBounds) bounds[index].Encapsulate(renderer.bounds);
                else bounds[index] = renderer.bounds;
                hasBounds = true;
            }
            halfHeight = Mathf.Max(halfHeight, Mathf.Max(bounds[index].extents.y, bounds[index].extents.x / panelAspect) * 1.23f);
            halfDepth = Mathf.Max(halfDepth, bounds[index].extents.z);
        }

        float panelWidth = 2f * halfHeight * panelAspect;
        for (int index = 0; index < atlasCharacters.Length; index++)
        {
            float offset = ((atlasCharacters.Length - 1) * 0.5f - index) * panelWidth;
            atlasCharacters[index].position += transform.position + Vector3.right * offset - bounds[index].center;
        }
        previewCam.transform.position = transform.position + Vector3.forward * (halfDepth + 3f);
        previewCam.orthographicSize = halfHeight;
        previewCam.farClipPlane = 2f * halfDepth + 6f;
    }

    internal void ApplySlots(string[] names, ushort[] slots)
    {
        if (previewAnimator == null) return;
        slotBinding ??= new PlayerAppearanceCatalog.SlotBinding(previewAnimator, names);
        if (slotBinding.Apply(slots)) Reframe();
    }

    internal void Reframe() => needsFraming = true;
}
