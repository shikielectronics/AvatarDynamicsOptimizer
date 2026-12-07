using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace SHIKI.AvatarOptimization.UI
{
    /// <summary>
    /// Covered-face overlay: translucent red "to remove" faces, cyan "protected" faces, the
    /// covering-garment toggle and the protected-face toggle. Ported from the Avatar Transmute
    /// optimization preview and fed only by the core <see cref="OccludedFacePreviewData"/> result.
    /// </summary>
    internal sealed class CoveredFacePreviewOverlay : IDisposable
    {
        private readonly AvatarPreviewView view;
        private readonly AvatarPreviewStrings strings;
        private readonly List<Mesh> ownedMeshes = new List<Mesh>();
        private readonly List<GameObject> overlayObjects = new List<GameObject>();
        private readonly List<GameObject> protectedOverlayObjects = new List<GameObject>();
        private Material sharedRemovedMaterial;
        private Material sharedProtectedMaterial;
        private string appliedKey;
        private int removedCount;
        private int protectedFaceCount;

        internal CoveredFacePreviewOverlay(AvatarPreviewView view, AvatarPreviewStrings strings)
        {
            this.view = view;
            this.strings = strings ?? new AvatarPreviewStrings();
        }

        internal bool HasOverlay => appliedKey != null;
        internal string AppliedKey => appliedKey;
        internal int RemovedCount => removedCount;
        internal int ProtectedFaceCount => protectedFaceCount;

        internal void Apply(OccludedFacePreviewData data, string key)
        {
            if (data == null) return;
            Clear();
            removedCount = data.RemovedCount;
            protectedFaceCount = data.ProtectedCount;
            appliedKey = key;
            var renderers = view.CopyRenderers;
            for (int i = 0; i < renderers.Length; i++)
            {
                var renderer = renderers[i];
                if (!renderer) continue;
                string id = view.RendererId(renderer);
                if (string.IsNullOrEmpty(id)) continue;
                if (data.RemovedByRendererId.TryGetValue(id, out var removed) && removed.Count > 0)
                    CreateFaceOverlay(renderer, removed, isProtected: false);
                if (data.ProtectedByRendererId.TryGetValue(id, out var protectedFaces) && protectedFaces.Count > 0)
                    CreateFaceOverlay(renderer, protectedFaces, isProtected: true);
            }
            view.ApplyCoveringVisibility();
            view.SetStatusText(strings.FaceCounts(removedCount, protectedFaceCount));
            view.MarkDirty();
        }

        internal void SetProtectedFacesVisible(bool visible)
        {
            if (appliedKey != null)
            {
                for (int i = 0; i < protectedOverlayObjects.Count; i++)
                    if (protectedOverlayObjects[i]) protectedOverlayObjects[i].SetActive(visible);
                view.MarkDirty();
            }
        }

        private void CreateFaceOverlay(Renderer sourceRenderer, HashSet<int> faces, bool isProtected)
        {
            var sourceMesh = CoreAvatarAnalyzer.MeshOf(sourceRenderer);
            if (!sourceMesh || faces == null || faces.Count == 0) return;
            var flatTriangles = new List<int>();
            for (int subMesh = 0; subMesh < sourceMesh.subMeshCount; subMesh++)
                flatTriangles.AddRange(sourceMesh.GetTriangles(subMesh));
            var indices = BuildHighlightTriangles(flatTriangles.ToArray(), faces);
            if (indices.Length == 0) return;
            var material = GetSharedOverlayMaterial(isProtected);
            if (!material) return;

            var overlayMesh = UnityEngine.Object.Instantiate(sourceMesh);
            overlayMesh.name = "SHIKI Face Highlight";
            overlayMesh.hideFlags = HideFlags.HideAndDontSave;
            overlayMesh.subMeshCount = 1;
            overlayMesh.SetTriangles(indices, 0, false);
            ownedMeshes.Add(overlayMesh);
            var overlayObject = new GameObject("SHIKI Face Highlight")
            { hideFlags = HideFlags.HideAndDontSave };
            overlayObject.transform.SetParent(sourceRenderer.transform, false);
            overlayObjects.Add(overlayObject);
            if (isProtected)
            {
                protectedOverlayObjects.Add(overlayObject);
                overlayObject.SetActive(view.ShowProtectedFaces);
            }
            if (sourceRenderer is SkinnedMeshRenderer sourceSkin)
            {
                var overlaySkin = overlayObject.AddComponent<SkinnedMeshRenderer>();
                overlaySkin.sharedMesh = overlayMesh;
                overlaySkin.bones = sourceSkin.bones;
                overlaySkin.rootBone = sourceSkin.rootBone;
                overlaySkin.localBounds = sourceSkin.localBounds;
                overlaySkin.sharedMaterial = material;
                overlaySkin.updateWhenOffscreen = sourceSkin.updateWhenOffscreen;
                overlaySkin.shadowCastingMode = ShadowCastingMode.Off;
                overlaySkin.receiveShadows = false;
            }
            else
            {
                var filter = overlayObject.AddComponent<MeshFilter>();
                var renderer = overlayObject.AddComponent<MeshRenderer>();
                filter.sharedMesh = overlayMesh;
                renderer.sharedMaterial = material;
                renderer.shadowCastingMode = ShadowCastingMode.Off;
                renderer.receiveShadows = false;
            }
        }

        internal static int[] BuildHighlightTriangles(int[] flattenedTriangles, IEnumerable<int> faceIndices)
        {
            if (flattenedTriangles == null || faceIndices == null) return Array.Empty<int>();
            var selected = faceIndices as HashSet<int> ?? new HashSet<int>(faceIndices);
            if (selected.Count == 0) return Array.Empty<int>();
            var triangles = new List<int>(Math.Min(flattenedTriangles.Length, selected.Count * 3));
            for (int face = 0, offset = 0; offset + 2 < flattenedTriangles.Length; face++, offset += 3)
            {
                if (!selected.Contains(face)) continue;
                triangles.Add(flattenedTriangles[offset]);
                triangles.Add(flattenedTriangles[offset + 1]);
                triangles.Add(flattenedTriangles[offset + 2]);
            }
            return triangles.ToArray();
        }

        private Material GetSharedOverlayMaterial(bool isProtected)
        {
            if (isProtected)
            {
                if (!sharedProtectedMaterial)
                    sharedProtectedMaterial = CreateOverlayMaterial(new Color(0.1f, 0.82f, 1f, 0.58f));
                return sharedProtectedMaterial;
            }
            if (!sharedRemovedMaterial)
                sharedRemovedMaterial = CreateOverlayMaterial(new Color(1f, 0.1f, 0.08f, 0.52f));
            return sharedRemovedMaterial;
        }

        private static Material CreateOverlayMaterial(Color color)
        {
            Shader shader = Shader.Find("Hidden/Internal-Colored");
            if (!shader) shader = Shader.Find("Unlit/Color");
            if (!shader) return null;
            var material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            material.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            material.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            material.SetInt("_Cull", (int)CullMode.Off);
            material.SetInt("_ZWrite", 0);
            material.SetInt("_ZTest", (int)CompareFunction.LessEqual);
            material.color = color;
            material.renderQueue = 3000;
            return material;
        }

        internal void Clear()
        {
            appliedKey = null;
            removedCount = 0;
            protectedFaceCount = 0;
            protectedOverlayObjects.Clear();
            for (int i = 0; i < overlayObjects.Count; i++)
                if (overlayObjects[i]) UnityEngine.Object.DestroyImmediate(overlayObjects[i]);
            overlayObjects.Clear();
            for (int i = 0; i < ownedMeshes.Count; i++)
                if (ownedMeshes[i]) UnityEngine.Object.DestroyImmediate(ownedMeshes[i]);
            ownedMeshes.Clear();
        }

        public void Dispose()
        {
            Clear();
            if (sharedRemovedMaterial) UnityEngine.Object.DestroyImmediate(sharedRemovedMaterial);
            sharedRemovedMaterial = null;
            if (sharedProtectedMaterial) UnityEngine.Object.DestroyImmediate(sharedProtectedMaterial);
            sharedProtectedMaterial = null;
        }
    }
}
