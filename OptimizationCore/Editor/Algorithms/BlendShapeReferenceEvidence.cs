using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Algorithms
{
    internal sealed class BlendShapeReferenceEvidence
    {
        private const int MaxAssetDepth = 6;
        private static readonly string[] BindingArrayNames = { "Values", "MorphTargetBindings" };

        public bool HasAnimationSource { get; private set; }
        public bool VrmExpressionScanFailed { get; private set; }

        public readonly HashSet<string> SerializedStrings = new HashSet<string>(StringComparer.Ordinal);
        public readonly Dictionary<Renderer, int> VrmHighestReferencedIndex = new Dictionary<Renderer, int>();
        public readonly HashSet<Mesh> ExternallyReferencedMeshes = new HashSet<Mesh>();
        public readonly HashSet<Renderer> ExternallyReferencedRenderers = new HashSet<Renderer>();

        public static BlendShapeReferenceEvidence Collect(GameObject root)
        {
            var evidence = new BlendShapeReferenceEvidence();
            if (!root) return evidence;

            foreach (var component in root.GetComponentsInChildren<Component>(true))
            {
                if (!component) continue;
                string typeName = component.GetType().Name;

                if (component is Animator ||
                    typeName == "VRCAvatarDescriptor" ||
                    typeName == "VRMBlendShapeProxy" ||
                    typeName == "Vrm10Instance")
                    evidence.HasAnimationSource = true;

                if (typeName == "VRMBlendShapeProxy")
                {
                    if (TryFindObjectReference(component, "BlendShapeAvatar", out var source))
                        evidence.ScanVrmProvider(component, source, root.transform);
                    else
                        evidence.VrmExpressionScanFailed = true;
                }
                else if (typeName == "Vrm10Instance")
                {
                    if (TryFindObjectReference(component, "Vrm", out var source))
                        evidence.ScanVrmProvider(component, source, root.transform);
                    else
                        evidence.VrmExpressionScanFailed = true;
                }

                evidence.CollectComponent(component);
            }

            return evidence;
        }

        public bool TryGetVrmHighestReferencedIndex(Renderer renderer, out int index)
        {
            index = -1;
            return renderer && VrmHighestReferencedIndex.TryGetValue(renderer, out index);
        }

        private static bool TryFindObjectReference(Component component, string propertyName,
            out UnityEngine.Object value)
        {
            value = null;
            try
            {
                using var serialized = new SerializedObject(component);
                var property = serialized.FindProperty(propertyName);
                if (property == null) return false;
                value = property.objectReferenceValue;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void ScanVrmProvider(Component provider, UnityEngine.Object source, Transform fallbackRoot)
        {
            if (!source) return;
            try
            {
                VisitAsset(source, provider.transform, fallbackRoot, new HashSet<int>(), 0);
            }
            catch (Exception)
            {
                VrmExpressionScanFailed = true;
            }
        }

        private void VisitAsset(UnityEngine.Object asset, Transform relativeRoot, Transform fallbackRoot,
            HashSet<int> visited, int depth)
        {
            if (!asset || asset is MonoScript) return;
            if (depth > MaxAssetDepth)
            {
                VrmExpressionScanFailed = true;
                return;
            }
            if (!visited.Add(asset.GetInstanceID())) return;
            if (!(asset is ScriptableObject scriptable)) return;

            try
            {
                using var serialized = new SerializedObject(scriptable);
                var property = serialized.GetIterator();
                bool enterChildren = true;
                while (property.NextVisible(enterChildren))
                {
                    enterChildren = true;
                    if (property.propertyType == SerializedPropertyType.ObjectReference)
                    {
                        var reference = property.objectReferenceValue;
                        if (reference is ScriptableObject childAsset)
                            VisitAsset(childAsset, relativeRoot, fallbackRoot, visited, depth + 1);
                        continue;
                    }

                    if (!property.isArray || Array.IndexOf(BindingArrayNames, property.name) < 0) continue;
                    ReadBindings(property, relativeRoot, fallbackRoot);
                }
            }
            catch (Exception)
            {
                VrmExpressionScanFailed = true;
            }
        }

        private void ReadBindings(SerializedProperty array, Transform relativeRoot, Transform fallbackRoot)
        {
            for (int i = 0; i < array.arraySize; i++)
            {
                var element = array.GetArrayElementAtIndex(i);
                if (element.propertyType != SerializedPropertyType.Generic)
                {
                    VrmExpressionScanFailed = true;
                    return;
                }
                var pathProperty = element.FindPropertyRelative("RelativePath");
                var indexProperty = element.FindPropertyRelative("Index");
                if (pathProperty == null || indexProperty == null ||
                    pathProperty.propertyType != SerializedPropertyType.String ||
                    indexProperty.propertyType != SerializedPropertyType.Integer)
                {
                    VrmExpressionScanFailed = true;
                    return;
                }

                var target = ResolveTransform(relativeRoot, fallbackRoot, pathProperty.stringValue);
                if (!target) continue;
                var skin = target.GetComponent<SkinnedMeshRenderer>();
                if (!skin || !skin.sharedMesh) continue;

                int index = indexProperty.intValue;
                if (index < 0) continue;
                if (!VrmHighestReferencedIndex.TryGetValue(skin, out int current) || index > current)
                    VrmHighestReferencedIndex[skin] = index;
            }
        }

        private static Transform ResolveTransform(Transform relativeRoot, Transform fallbackRoot, string path)
        {
            if (string.IsNullOrEmpty(path)) return relativeRoot;
            if (relativeRoot)
            {
                var resolved = relativeRoot.Find(path);
                if (resolved) return resolved;
            }
            if (fallbackRoot && fallbackRoot != relativeRoot)
                return fallbackRoot.Find(path);
            return null;
        }

        private static bool IsUnityNamespace(Type type)
        {
            var ns = type.Namespace ?? "";
            return ns.StartsWith("UnityEngine", StringComparison.Ordinal) ||
                   ns.StartsWith("UnityEditor", StringComparison.Ordinal);
        }

        private void CollectComponent(Component component)
        {
            try
            {
                using var serialized = new SerializedObject(component);
                var property = serialized.GetIterator();
                bool enterChildren = true;
                while (property.NextVisible(enterChildren))
                {
                    enterChildren = true;
                    if (property.propertyType == SerializedPropertyType.String)
                    {
                        var value = property.stringValue;
                        if (!string.IsNullOrEmpty(value)) SerializedStrings.Add(value);
                    }
                    else if (property.propertyType == SerializedPropertyType.ObjectReference)
                    {
                        var reference = property.objectReferenceValue;
                        if (reference is RuntimeAnimatorController || reference is AnimationClip)
                            HasAnimationSource = true;
                        else if (reference is Mesh mesh && !(component is Renderer) && !(component is MeshFilter))
                            ExternallyReferencedMeshes.Add(mesh);
                        else if (reference is Renderer renderer && !(component is Renderer) &&
                                 !IsUnityNamespace(component.GetType()))
                            ExternallyReferencedRenderers.Add(renderer);
                    }
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
