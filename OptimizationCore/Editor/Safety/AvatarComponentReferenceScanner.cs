using System;
using System.Collections.Generic;
using SHIKI.AvatarOptimization.Safety.Animation;
using UnityEditor;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Safety
{
    public static class AvatarComponentReferenceScanner
    {
        public static void Scan(GameObject root, AvatarReferenceGraph graph, bool conservativeUnknownScan)
        {
            if (!root || graph == null) return;
            var scan = CreateScan(root, graph, conservativeUnknownScan);
            while (!scan.Step(int.MaxValue)) { }
        }

        public static ScanOperation CreateScan(GameObject root, AvatarReferenceGraph graph,
            bool conservativeUnknownScan)
        {
            return new ScanOperation(root, graph, conservativeUnknownScan);
        }

        public sealed class ScanOperation
        {
            private readonly GameObject root;
            private readonly AvatarReferenceGraph graph;
            private readonly bool conservativeUnknownScan;
            private Component[] components;
            private int index;
            private bool complete;
            private bool cancelled;

            internal ScanOperation(GameObject root, AvatarReferenceGraph graph, bool conservativeUnknownScan)
            {
                this.root = root;
                this.graph = graph;
                this.conservativeUnknownScan = conservativeUnknownScan;
                complete = !root || graph == null;
            }

            public bool IsComplete => complete;
            public bool IsCancelled => cancelled;

            public float Progress
            {
                get
                {
                    if (complete) return 1f;
                    if (components == null || components.Length == 0) return 0f;
                    return Mathf.Clamp01((float)index / components.Length);
                }
            }

            public void Cancel()
            {
                if (complete) return;
                cancelled = true;
                components = null;
            }

            public bool Step(int componentBudget = 32)
            {
                if (complete || cancelled) return true;
                if (!root)
                {
                    Cancel();
                    return true;
                }
                if (components == null)
                    components = root.GetComponentsInChildren<Component>(true);

                int quota = Math.Max(1, componentBudget);
                while (index < components.Length)
                {
                    if (quota <= 0) return false;
                    var component = components[index++];
                    quota--;
                    if (!component) continue;
                    ScanComponent(component, graph, conservativeUnknownScan);
                }

                complete = true;
                components = null;
                return true;
            }
        }

        private static void ScanComponent(Component c, AvatarReferenceGraph graph, bool conservativeUnknownScan)
        {
            string typeName = c.GetType().Name;
            if (typeName == "VRCAvatarDescriptor")
                ScanVrcDescriptor(c, graph);
            else if (typeName == "VRCContactSender" || typeName == "VRCContactReceiver")
                ScanContact(c, graph);
            else if (typeName == "VRMBlendShapeProxy" || typeName == "Vrm10Instance")
                ScanSerializedReferences(c, typeName, graph, ReferenceConfidence.Exact);
            else if (typeName.IndexOf("Constraint", StringComparison.OrdinalIgnoreCase) >= 0)
                ScanSerializedReferences(c, typeName, graph, ReferenceConfidence.Conservative);
            else if (conservativeUnknownScan && IsPotentialExternalScript(c))
                ScanSerializedReferences(c, typeName, graph, ReferenceConfidence.Conservative);
        }

        private static void ScanVrcDescriptor(Component descriptor, AvatarReferenceGraph graph)
        {
            try
            {
                using var so = new SerializedObject(descriptor);
                var visemeMesh = so.FindProperty("VisemeSkinnedMesh")?.objectReferenceValue as SkinnedMeshRenderer;
                if (visemeMesh)
                {
                    graph.AddProtection(visemeMesh, ProtectionScope.MeshGeometry, ReferenceConfidence.Exact,
                        "VRCAvatarDescriptor.Viseme", "Viseme SkinnedMeshRenderer.");
                    var bsProp = so.FindProperty("VisemeBlendShapes");
                    if (bsProp != null && bsProp.isArray)
                    {
                        for (int i = 0; i < bsProp.arraySize; i++)
                        {
                            string bs = bsProp.GetArrayElementAtIndex(i)?.stringValue;
                            if (!string.IsNullOrEmpty(bs)) graph.MarkProtectedBlendShape(bs);
                        }
                    }
                }

                var eyeLook = so.FindProperty("customEyeLookSettings");
                if (eyeLook != null)
                {
                    var leftEye = eyeLook.FindPropertyRelative("leftEye")?.objectReferenceValue as Transform;
                    var rightEye = eyeLook.FindPropertyRelative("rightEye")?.objectReferenceValue as Transform;
                    var eyelids = eyeLook.FindPropertyRelative("eyelidsSkinnedMesh")?.objectReferenceValue as SkinnedMeshRenderer;
                    if (leftEye) graph.AddProtection(leftEye, ProtectionScope.BoneTransform, ReferenceConfidence.Exact, "VRCAvatarDescriptor.EyeLook", "Left eye bone.");
                    if (rightEye) graph.AddProtection(rightEye, ProtectionScope.BoneTransform, ReferenceConfidence.Exact, "VRCAvatarDescriptor.EyeLook", "Right eye bone.");
                    if (eyelids) graph.AddProtection(eyelids, ProtectionScope.MeshGeometry, ReferenceConfidence.Exact, "VRCAvatarDescriptor.EyeLook", "Eyelids SkinnedMeshRenderer.");
                }
            }
            catch (Exception e)
            {
                graph.AddUnresolved(new UnresolvedReferenceEntry("VRCAvatarDescriptor", e.Message, descriptor));
            }
        }

        private static void ScanContact(Component contact, AvatarReferenceGraph graph)
        {
            graph.AddProtection(contact.transform, ProtectionScope.BoneTransform, ReferenceConfidence.Exact,
                contact.GetType().Name, "VRC Contact transform.");
            ScanSerializedReferences(contact, contact.GetType().Name, graph, ReferenceConfidence.Exact);
        }

        private static void ScanSerializedReferences(Component c, string sourceName,
            AvatarReferenceGraph graph, ReferenceConfidence confidence)
        {
            try
            {
                using var so = new SerializedObject(c);
                var prop = so.GetIterator();
                while (prop.NextVisible(true))
                {
                    if (prop.propertyType != SerializedPropertyType.ObjectReference) continue;
                    var obj = prop.objectReferenceValue;
                    if (!obj) continue;
                    if (obj is Transform t)
                        graph.AddProtection(t, ProtectionScope.BoneTransform, confidence, sourceName, $"Referenced by {sourceName}.{prop.propertyPath}.");
                    else if (obj is GameObject go)
                        graph.AddProtection(go, ProtectionScope.GameObjectActive, confidence, sourceName, $"Referenced by {sourceName}.{prop.propertyPath}.");
                    else if (obj is Renderer r)
                        graph.AddProtection(r, ProtectionScope.RendererEnabled, confidence, sourceName, $"Referenced by {sourceName}.{prop.propertyPath}.");
                    else if (obj is Material m)
                        graph.AddProtection(m, ProtectionScope.Material, confidence, sourceName, $"Referenced by {sourceName}.{prop.propertyPath}.");
                }
            }
            catch (Exception e)
            {
                graph.AddUnresolved(new UnresolvedReferenceEntry(sourceName, e.Message, c));
            }
        }

        private static bool IsPotentialExternalScript(Component c)
        {
            if (c is Transform || c is Renderer || c is MeshFilter || c is Collider || c is Animator) return false;
            var ns = c.GetType().Namespace ?? "";
            return !ns.StartsWith("UnityEngine", StringComparison.Ordinal);
        }
    }
}
