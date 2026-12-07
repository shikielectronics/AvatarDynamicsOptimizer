using SHIKI.ADO;
using UnityEditor;
using UnityEngine;

namespace SHIKI.ADO.Editor
{
    [CustomEditor(typeof(AdoAvatarOptimizer))]
    public sealed class AdoAvatarOptimizerEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            var optimizer = (AdoAvatarOptimizer)target;
            EditorGUILayout.HelpBox(AdoLocalizer.Get("inspector_help"), MessageType.Info);
            var serialized = new SerializedObject(optimizer);
            serialized.Update();
            EditorGUILayout.PropertyField(serialized.FindProperty("enabledOptimization"),
                new GUIContent(AdoLocalizer.Get("inspector_enabled")));
            EditorGUILayout.PropertyField(serialized.FindProperty("applyOnVrcSdkBuild"),
                new GUIContent(AdoLocalizer.Get("inspector_vrcsdk")));
            EditorGUILayout.PropertyField(serialized.FindProperty("applyOnNdmfBuild"),
                new GUIContent(AdoLocalizer.Get("inspector_ndmf")));
            EditorGUILayout.PropertyField(serialized.FindProperty("profile"),
                new GUIContent(AdoLocalizer.Get("inspector_profile")), true);
            serialized.ApplyModifiedProperties();
            EditorGUILayout.Space();
            if (GUILayout.Button(AdoLocalizer.Get("inspector_open")))
            {
                AdoWindow.OpenWithAvatar(optimizer.gameObject);
            }
        }
    }
}
