using UnityEditor;
using UnityEngine;

[CustomEditor(typeof(LoadingPatternMotion))]
public sealed class LoadingPatternMotionEditor : Editor
{
    /// <summary>Draws the scroll settings and the shared animation preview button.</summary>
    public override void OnInspectorGUI()
    {
        DrawDefaultInspector();

        var motion = (LoadingPatternMotion)target;
        using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode ||
                                            EditorUtility.IsPersistent(motion) || !motion.isActiveAndEnabled))
        {
            if (GUILayout.Button(motion.IsPreviewing ? "미리보기 중지" : "미리보기"))
                motion.TogglePreview();
        }
    }
}
