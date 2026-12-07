using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace SHIKI.AvatarOptimization.UI
{
    /// <summary>
    /// Compatibility facade over <see cref="AvatarPreviewView"/> for callers that only need a plain
    /// source-avatar preview with mesh overrides. All interaction, framing and lighting come from
    /// the shared view, so it matches the Avatar Transmute optimization preview exactly.
    /// </summary>
    public sealed class OptimizationPreviewController : IDisposable
    {
        private readonly AvatarPreviewView view;

        public static int ActiveInstanceCount => AvatarPreviewView.ActiveInstanceCount;

        public int OwnedResourceCount => view != null && !view.IsDisposed ? view.OwnedResourceCount : 0;

        public OptimizationPreviewController(VisualElement host)
        {
            view = new AvatarPreviewView(host, AvatarPreviewMode.Original);
        }

        public string EmptyMessage
        {
            get => view.Strings.ChooseAvatar;
            set => view.Strings.ChooseAvatar = value;
        }

        public bool IsDisposed => view.IsDisposed;

        public bool Wireframe => view.Wireframe;

        public void SetWireframe(bool value) => view.SetWireframe(value);

        /// <summary>
        /// Replaces renderer meshes in the preview copy only. Keys are deterministic hierarchy
        /// paths from <see cref="HierarchyId.Of"/>; the caller keeps ownership of the meshes.
        /// </summary>
        public void SetMeshOverrides(IReadOnlyDictionary<string, Mesh> meshes) => view.SetMeshOverrides(meshes);

        public void ClearMeshOverrides() => view.ClearMeshOverrides();

        public void SetCameraView(string viewName)
        {
            switch (viewName)
            {
                case "Side":
                    view.SetViewIndex(1);
                    break;
                case "Back":
                    view.SetViewIndex(2);
                    break;
                default:
                    view.SetViewIndex(0);
                    break;
            }
        }

        public void ResetView() => view.ResetView();

        public void SetAvatar(GameObject source) => view.SetAvatar(source);

        public void Dispose() => view.Dispose();
    }
}
