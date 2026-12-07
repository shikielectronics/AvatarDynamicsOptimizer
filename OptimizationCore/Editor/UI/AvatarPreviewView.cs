using System;
using System.Collections.Generic;
using System.Globalization;
using SHIKI.UI;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace SHIKI.AvatarOptimization.UI
{
    public enum AvatarPreviewMode
    {
        Original,
        CoveredFaces,
        Bones
    }

    /// <summary>Geometry handed to a caller-supplied overlay draw callback.</summary>
    public readonly struct AvatarPreviewDrawContext
    {
        public AvatarPreviewDrawContext(Rect rect, Camera camera)
        {
            Rect = rect;
            Camera = camera;
        }

        public Rect Rect { get; }
        public Camera Camera { get; }

        /// <summary>Projects a world position to GUI coordinates inside <see cref="Rect"/>.</summary>
        public Vector2 ToGuiPoint(Vector3 world, out bool visible)
        {
            visible = false;
            if (Camera == null) return Vector2.zero;
            var screen = Camera.WorldToScreenPoint(world);
            visible = screen.z > 0f;
            float pixelWidth = Mathf.Max(1f, Camera.pixelWidth);
            float pixelHeight = Mathf.Max(1f, Camera.pixelHeight);
            return new Vector2(Rect.x + screen.x / pixelWidth * Rect.width,
                Rect.y + Rect.height - screen.y / pixelHeight * Rect.height);
        }
    }

    /// <summary>
    /// The shared optimization preview. Reproduces the Avatar Transmute interaction model exactly:
    /// left/middle drag pans, right drag orbits, wheel zooms, double-click resets, the context click
    /// is consumed and the pointer is captured through <see cref="GUIUtility.hotControl"/>.
    /// Camera framing, lighting and colours are the Avatar Transmute values.
    /// </summary>
    public sealed class AvatarPreviewView : IDisposable
    {
        private const double CoverAnalysisDebounceSeconds = 0.28;
        private const double BonePlanDebounceSeconds = 0.18;

        private readonly AvatarPreviewMode mode;
        private readonly AvatarPreviewStrings strings;
        private readonly IMGUIContainer view;
        private readonly Label status;
        private readonly Label boneDetails;
        private readonly ShikiSwitch wireframeToggle;
        private readonly ShikiSwitch garmentToggle;
        private readonly ShikiSwitch protectedToggle;
        private readonly ShikiSwitch alwaysKeptBonesToggle;
        private readonly ShikiSegmented boneViewSwitch;
        private readonly Dictionary<string, Renderer> renderersById =
            new Dictionary<string, Renderer>(StringComparer.Ordinal);
        private readonly Dictionary<string, Mesh> reducedMeshes =
            new Dictionary<string, Mesh>(StringComparer.Ordinal);
        private readonly AvatarPreviewPointerTracker pointer = new AvatarPreviewPointerTracker();
        private readonly BoneMergePreviewOverlay boneOverlay;
        private readonly CoveredFacePreviewOverlay coverOverlay;

        private PreviewRenderUtility preview;
        private GameObject sourceAvatar;
        private GameObject copy;
        private Texture renderedTexture;
        private Bounds bounds;
        private Vector3 focus;
        private Vector3 up = Vector3.up;
        private Vector3 forward = Vector3.forward;
        private float yaw;
        private float pitch;
        private float distance;
        private float defaultDistance = 2f;
        private float minDistance = 0.1f;
        private float maxDistance = 20f;
        private float avatarHeight = 1.7f;
        private float lastWidth = -1f;
        private float lastHeight = -1f;
        private Renderer[] copyRenderers = Array.Empty<Renderer>();
        private bool[] originalRendererEnabled = Array.Empty<bool>();
        private bool[] coveringRenderer = Array.Empty<bool>();
        private bool dirty = true;
        private bool disposed;
        private bool wireframe;
        private int pointerControlId;
        private int revision;
        private int hoveredOverlayIndex = -1;
        private int pinnedOverlayIndex = -1;

        // Covered-face analysis state.
        private OccludedFaceRemover.OccludedFacePreviewStage coverStage;
        private string coverStageKey;
        private bool coverStageHooked;
        private string pendingCoverKey;
        private string lastCoverSettingsKey;
        private OccludedFacePreviewData lastCoverData;
        private int coverRequestGeneration;
        private double coverAnalysisDeadline;
        private bool coverDebounceHooked;

        // Bone plan state.
        private BoneMergeOptimizer.PreviewStage boneStage;
        private string boneStageKey;
        private bool boneStageHooked;
        private string bonePlanSettingsKey;
        private double bonePlanDeadline;
        private bool boneDebounceHooked;

        public AvatarPreviewView(VisualElement host, AvatarPreviewMode mode,
            AvatarPreviewStrings strings = null)
        {
            this.mode = mode;
            // The controller path passes no strings; never let the optional argument leak as null
            // into the toggle rows below (that was a NullReferenceException in the ctor).
            strings ??= new AvatarPreviewStrings();
            this.strings = strings;
            ActiveInstanceCount++;
            AssemblyReloadEvents.beforeAssemblyReload += Dispose;
            EditorApplication.quitting += Dispose;

            Content = new VisualElement { name = "avatar-preview-content" };
            Content.style.flexGrow = 1f;
            Content.style.flexDirection = FlexDirection.Column;
            Content.style.minHeight = 0f;

            view = new IMGUIContainer(Draw) { name = "avatar-preview-canvas" };
            view.style.flexGrow = 1f;
            view.style.minHeight = new Length(280f, LengthUnit.Pixel);
            view.style.width = Length.Percent(100f);
            view.style.overflow = Overflow.Hidden;
            Content.Add(view);

            status = new Label(this.strings.Loading) { name = "avatar-preview-status" };
            status.style.whiteSpace = WhiteSpace.Normal;
            status.style.marginTop = 8f;
            status.style.marginBottom = 4f;
            Content.Add(status);

            boneDetails = new Label(string.Empty) { name = "avatar-preview-bone-details" };
            boneDetails.style.whiteSpace = WhiteSpace.Normal;
            boneDetails.style.minHeight = 38f;
            boneDetails.style.marginTop = 4f;
            boneDetails.style.paddingTop = 5f;
            boneDetails.style.paddingBottom = 5f;
            boneDetails.style.paddingLeft = 5f;
            boneDetails.style.paddingRight = 5f;
            boneDetails.style.borderTopLeftRadius = 6f;
            boneDetails.style.borderTopRightRadius = 6f;
            boneDetails.style.borderBottomLeftRadius = 6f;
            boneDetails.style.borderBottomRightRadius = 6f;
            boneDetails.style.backgroundColor = new Color(0.5f, 0.5f, 0.5f, 0.12f);
            boneDetails.style.display = mode == AvatarPreviewMode.Bones ? DisplayStyle.Flex : DisplayStyle.None;
            Content.Add(boneDetails);

            if (mode == AvatarPreviewMode.CoveredFaces)
            {
                garmentToggle = AddToggleRow(strings.ShowGarments);
                garmentToggle.SetValueWithoutNotify(true);
                garmentToggle.RegisterValueChangedCallback(evt => SetCoveringGarmentsVisible(evt.newValue));
                protectedToggle = AddToggleRow(strings.ShowProtected);
                protectedToggle.SetValueWithoutNotify(true);
                protectedToggle.RegisterValueChangedCallback(evt => SetProtectedFacesVisible(evt.newValue));
                coverOverlay = new CoveredFacePreviewOverlay(this, this.strings);
            }
            wireframeToggle = AddToggleRow(strings.Wireframe);
            wireframeToggle.RegisterValueChangedCallback(evt => SetWireframe(evt.newValue));

            if (mode == AvatarPreviewMode.Bones)
            {
                var viewRow = new VisualElement { name = "avatar-preview-bone-view-row" };
                viewRow.style.flexDirection = FlexDirection.Row;
                viewRow.style.alignItems = Align.Center;
                viewRow.style.minHeight = 30f;
                viewRow.style.paddingTop = 2f;
                viewRow.style.paddingBottom = 2f;
                boneViewSwitch = new ShikiSegmented(new[] { strings.BoneBefore, strings.BoneAfter })
                {
                    name = "avatar-preview-bone-view"
                };
                boneViewSwitch.RegisterValueChangedCallback(evt =>
                    SetBoneView(evt.newValue == 1 ? AvatarPreviewBoneView.After : AvatarPreviewBoneView.Before));
                viewRow.Add(boneViewSwitch);
                Content.Add(viewRow);

                alwaysKeptBonesToggle = AddToggleRow(strings.ShowAlwaysKeptBones);
                alwaysKeptBonesToggle.SetValueWithoutNotify(false);
                alwaysKeptBonesToggle.RegisterValueChangedCallback(evt => SetAlwaysKeptBonesVisible(evt.newValue));

                var legend = new VisualElement { name = "avatar-preview-bone-legend" };
                legend.style.flexDirection = FlexDirection.Row;
                legend.style.flexWrap = Wrap.Wrap;
                legend.style.marginTop = 6f;
                AddLegendLabel(legend, strings.LegendKept, AvatarPreviewBoneColor.Kept);
                AddLegendLabel(legend, strings.LegendMerge, AvatarPreviewBoneColor.Merge);
                AddLegendLabel(legend, strings.LegendProtected, AvatarPreviewBoneColor.Protected);
                Content.Add(legend);
                boneOverlay = new BoneMergePreviewOverlay(this, this.strings);
            }

            view.RegisterCallback<WheelEvent>(OnWheel);
            view.RegisterCallback<ContextClickEvent>(OnContextClick);
            view.RegisterCallback<DetachFromPanelEvent>(_ => Dispose());

            if (host != null) host.Add(Content);
        }

        public static int ActiveInstanceCount { get; private set; }

        public int OwnedResourceCount => (preview != null ? 1 : 0) + (copy != null ? 1 : 0);

        public VisualElement Content { get; }
        public AvatarPreviewMode Mode => mode;
        public AvatarPreviewStrings Strings => strings;
        public bool IsDisposed => disposed;
        public GameObject SourceAvatar => sourceAvatar;
        public GameObject Copy => copy;
        public bool Wireframe => wireframe;
        public bool ShowCoveringGarments { get; private set; } = true;
        public bool ShowProtectedFaces { get; private set; } = true;
        public AvatarPreviewBoneView BoneView { get; private set; } = AvatarPreviewBoneView.Before;
        public bool ShowAlwaysKeptBones { get; private set; }

        /// <summary>Raised when the before/after switch or the always-kept toggle changes.</summary>
        public event Action BoneDisplayChanged;

        /// <summary>Builds the core config used for the analyses. May be null for the original mode.</summary>
        public Func<OptimizationConfig> ConfigProvider { get; set; }

        /// <summary>Optional caller hook applied to the clone before it becomes visible.</summary>
        public Action<GameObject> ConfigureCopy { get; set; }

        /// <summary>Optional caller-provided key; when null a revision counter is used.</summary>
        public Func<string> SettingsKeyProvider { get; set; }

        /// <summary>Extra overlay drawing on top of the rendered avatar.</summary>
        public Action<AvatarPreviewDrawContext> DrawOverlay { get; set; }

        /// <summary>Optional pick function for <see cref="OverlayClicked"/> on left click.</summary>
        public Func<Vector2, int> PickOverlay { get; set; }

        public Action<int> OverlayClicked { get; set; }

        public event Action BonePlanChanged;

        /// <summary>Raised when the view returns to its home camera, so a segmented control can follow.</summary>
        public event Action ViewReset;

        public AvatarBonePreviewSummary BoneSummary { get; private set; }

        public bool IsBoneSummaryStale =>
            BoneSummary != null && bonePlanSettingsKey != null &&
            !string.Equals(bonePlanSettingsKey, CurrentSettingsKey, StringComparison.Ordinal);

        internal Renderer[] CopyRenderers => copyRenderers;
        internal float AvatarHeight => avatarHeight;
        internal string BoneDetailsText => boneDetails.text;
        internal Rect ViewRect => view == null
            ? new Rect(0f, 0f, 0f, 0f)
            : new Rect(0f, 0f, view.contentRect.width, view.contentRect.height);

        private string CurrentSettingsKey
        {
            get
            {
                if (SettingsKeyProvider != null) return SettingsKeyProvider() ?? string.Empty;
                return revision.ToString(CultureInfo.InvariantCulture);
            }
        }

        internal void SetStatusText(string text)
        {
            if (disposed || status == null) return;
            status.text = text ?? string.Empty;
        }

        public void SetStatus(string text) => SetStatusText(text);

        internal void SetBoneDetailsText(string text)
        {
            if (disposed || boneDetails == null) return;
            boneDetails.text = text ?? string.Empty;
        }

        internal void MarkDirty()
        {
            dirty = true;
            RequestRepaint();
        }

        private ShikiSwitch AddToggleRow(string labelText)
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.alignItems = Align.Center;
            row.style.justifyContent = Justify.SpaceBetween;
            row.style.minHeight = 30f;
            row.style.paddingTop = 2f;
            row.style.paddingBottom = 2f;
            var label = new Label(labelText);
            label.style.flexGrow = 1f;
            label.style.minWidth = 0f;
            label.style.marginRight = 12f;
            label.style.whiteSpace = WhiteSpace.Normal;
            label.style.color = new Color(0.6f, 0.6f, 0.6f);
            row.Add(label);
            var toggle = new ShikiSwitch();
            toggle.style.flexShrink = 0f;
            row.Add(toggle);
            Content.Add(row);
            return toggle;
        }

        private static void AddLegendLabel(VisualElement parent, string text, AvatarPreviewBoneColor color)
        {
            var label = new Label(text);
            label.style.marginRight = 12f;
            label.style.color = BoneMergePreviewOverlay.BoneColor(color);
            parent.Add(label);
        }

        public void SetAvatar(GameObject source)
        {
            if (disposed) return;
            if (!source)
            {
                ReleaseAvatarCopy();
                sourceAvatar = null;
                SetStatusText(strings.ChooseAvatar);
                MarkDirty();
                return;
            }
            if (source == sourceAvatar && copy && preview != null) return;
            ReleaseAvatarCopy();
            sourceAvatar = source;
            CreateCopy(source);
            MarkDirty();
        }

        private void EnsureAvatarCopy()
        {
            if (disposed) return;
            if (sourceAvatar && (copy == null || preview == null)) CreateCopy(sourceAvatar);
        }

        private void CreateCopy(GameObject source)
        {
            if (disposed || !source) return;
            try
            {
                GameObject holder = null;
                try
                {
                    holder = new GameObject("SHIKI Optimization Preview")
                    { hideFlags = HideFlags.HideAndDontSave };
                    holder.SetActive(false);
                    copy = UnityEngine.Object.Instantiate(source, holder.transform, false);
                    if (!copy) throw new InvalidOperationException(strings.Unavailable);
                    copy.name = "SHIKI Optimization Preview Copy";
                    copy.hideFlags = HideFlags.HideAndDontSave;
                    foreach (var behaviour in copy.GetComponentsInChildren<Behaviour>(true))
                        if (behaviour) behaviour.enabled = false;
                    ConfigureCopy?.Invoke(copy);
                    copy.SetActive(false);
                    copy.transform.SetParent(null, true);
                }
                finally
                {
                    if (holder) UnityEngine.Object.DestroyImmediate(holder);
                }

                preview = new PreviewRenderUtility();
                preview.AddSingleGO(copy);
                copy.SetActive(true);
                preview.cameraFieldOfView = AvatarPreviewFraming.FieldOfView;
                preview.camera.nearClipPlane = 0.01f;
                preview.camera.farClipPlane = 1000f;
                AvatarPreviewLighting.Apply(preview);

                CacheRenderersAndBounds();
                ApplyReducedMeshes();
                dirty = true;
                SetStatusText(strings.Controls);
                if (mode == AvatarPreviewMode.Bones) StartBoneStage(true);
                if (mode == AvatarPreviewMode.CoveredFaces) ScheduleCoverAnalysis();
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                ReleaseAvatarCopy();
                SetStatusText(strings.Unavailable);
            }
            RequestRepaint();
        }

        private void CacheRenderersAndBounds()
        {
            copyRenderers = copy.GetComponentsInChildren<Renderer>(true);
            originalRendererEnabled = new bool[copyRenderers.Length];
            coveringRenderer = new bool[copyRenderers.Length];
            renderersById.Clear();
            up = copy.transform.up.sqrMagnitude > 0.001f ? copy.transform.up.normalized : Vector3.up;
            forward = copy.transform.forward.sqrMagnitude > 0.001f
                ? copy.transform.forward.normalized : Vector3.forward;
            yaw = 0f;
            pitch = 0f;
            hoveredOverlayIndex = pinnedOverlayIndex = -1;
            boneOverlay?.Clear();
            var config = CurrentConfig();
            for (int i = 0; i < copyRenderers.Length; i++)
            {
                var renderer = copyRenderers[i];
                if (!renderer) continue;
                originalRendererEnabled[i] = renderer.enabled;
                string id = RendererId(renderer);
                if (!string.IsNullOrEmpty(id))
                {
                    renderersById[id] = renderer;
                    coveringRenderer[i] = OccludedFaceRemover.Role(renderer, config?.FindRule(id)) ==
                        OcclusionRole.Cover;
                }
            }
            ApplyCoveringVisibility();
            UpdateVisibleBounds(false);
        }

        private OptimizationConfig CurrentConfig() => ConfigProvider?.Invoke();

        internal string RendererId(Renderer renderer) =>
            copy && renderer ? HierarchyId.Of(copy.transform, renderer.transform) : string.Empty;

        internal Renderer RendererById(string id) =>
            id != null && renderersById.TryGetValue(id, out var renderer) ? renderer : null;

        private void UpdateVisibleBounds(bool preserveZoom)
        {
            if (!copy) return;
            bool haveBounds = false;
            for (int i = 0; i < copyRenderers.Length; i++)
            {
                var renderer = copyRenderers[i];
                if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                if (!(renderer is SkinnedMeshRenderer) && !(renderer is MeshRenderer)) continue;
                if (!CoreAvatarAnalyzer.MeshOf(renderer)) continue;
                var candidate = AvatarPreviewFraming.RendererBounds(renderer);
                if (!IsFiniteBounds(candidate) || candidate.size.sqrMagnitude <= 1e-12f) continue;
                if (!haveBounds) { bounds = candidate; haveBounds = true; }
                else bounds.Encapsulate(candidate);
            }
            if (!haveBounds) bounds = new Bounds(copy.transform.position, Vector3.one * 1.7f);
            focus = bounds.center;
            var extents = bounds.extents;
            avatarHeight = Mathf.Max(2f * (Mathf.Abs(up.x) * extents.x +
                Mathf.Abs(up.y) * extents.y + Mathf.Abs(up.z) * extents.z), 0.01f);
            UpdateFraming(ViewRect, preserveZoom);
        }

        private static bool IsFiniteBounds(Bounds value)
        {
            var center = value.center;
            var size = value.size;
            return IsFinite(center.x) && IsFinite(center.y) && IsFinite(center.z) &&
                   IsFinite(size.x) && IsFinite(size.y) && IsFinite(size.z);
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private void UpdateFraming(Rect rect, bool preserveZoom)
        {
            if (preview == null) return;
            float zoomScale = preserveZoom && defaultDistance > 0.001f ? distance / defaultDistance : 1f;
            float aspect = rect.height > 1f ? rect.width / rect.height : 1f;
            preview.camera.aspect = Mathf.Max(aspect, 0.1f);
            defaultDistance = AvatarPreviewFraming.Distance(bounds, preview.camera.fieldOfView, aspect);
            minDistance = Mathf.Max(avatarHeight * 0.05f, 0.05f);
            maxDistance = Mathf.Max(defaultDistance * 8f, minDistance * 2f);
            distance = Mathf.Clamp(defaultDistance * zoomScale, minDistance, maxDistance);
        }

        public void SetMeshOverrides(IReadOnlyDictionary<string, Mesh> meshes)
        {
            if (disposed) return;
            EnsureAvatarCopy();
            reducedMeshes.Clear();
            if (meshes != null)
            {
                foreach (var pair in meshes)
                {
                    if (string.IsNullOrEmpty(pair.Key) || !pair.Value) continue;
                    reducedMeshes[pair.Key] = pair.Value;
                }
            }
            ApplyReducedMeshes();
            dirty = true;
            RequestRepaint();
        }

        public void ClearMeshOverrides() => SetMeshOverrides(null);

        private void ApplyReducedMeshes()
        {
            if (copyRenderers.Length == 0 || !sourceAvatar) return;
            foreach (var pair in renderersById)
            {
                if (!pair.Value) continue;
                Mesh mesh = null;
                if (reducedMeshes.TryGetValue(pair.Key, out var reduced) && reduced)
                    mesh = reduced;
                else
                {
                    var sourceNode = HierarchyId.Resolve(sourceAvatar.transform, pair.Key);
                    var sourceRenderer = sourceNode ? sourceNode.GetComponent<Renderer>() : null;
                    mesh = sourceRenderer ? CoreAvatarAnalyzer.MeshOf(sourceRenderer) : null;
                }
                if (!mesh) continue;
                if (pair.Value is SkinnedMeshRenderer skinned) skinned.sharedMesh = mesh;
                else
                {
                    var filter = pair.Value.GetComponent<MeshFilter>();
                    if (filter) filter.sharedMesh = mesh;
                }
            }
        }

        public void SetWireframe(bool enabled)
        {
            if (disposed) return;
            wireframe = enabled;
            if (wireframeToggle != null) wireframeToggle.SetValueWithoutNotify(enabled);
            dirty = true;
            RequestRepaint();
        }

        public void SetBoneView(AvatarPreviewBoneView value)
        {
            if (disposed || BoneView == value) return;
            BoneView = value;
            if (boneViewSwitch != null)
                boneViewSwitch.SetValueWithoutNotify(value == AvatarPreviewBoneView.After ? 1 : 0);
            boneOverlay?.SetView(value);
            UpdateBoneStatus();
            dirty = true;
            RequestRepaint();
            BoneDisplayChanged?.Invoke();
        }

        public void SetAlwaysKeptBonesVisible(bool visible)
        {
            if (disposed || ShowAlwaysKeptBones == visible) return;
            ShowAlwaysKeptBones = visible;
            if (alwaysKeptBonesToggle != null) alwaysKeptBonesToggle.SetValueWithoutNotify(visible);
            boneOverlay?.SetShowAlwaysKeptBones(visible);
            dirty = true;
            RequestRepaint();
            BoneDisplayChanged?.Invoke();
        }

        private void UpdateBoneStatus()
        {
            if (BoneSummary == null) return;
            SetStatusText(BoneView == AvatarPreviewBoneView.After
                ? strings.BoneAfterCounts(BoneSummary.EstimatedBones)
                : strings.BoneCounts(BoneSummary.SkinBones, BoneSummary.EstimatedBones));
        }

        internal void ApplyCoveringVisibility()
        {
            for (int i = 0; i < copyRenderers.Length; i++)
            {
                if (!copyRenderers[i]) continue;
                copyRenderers[i].enabled = originalRendererEnabled[i] &&
                    (ShowCoveringGarments || !coveringRenderer[i]);
            }
        }

        public void SetCoveringGarmentsVisible(bool visible)
        {
            if (disposed) return;
            ShowCoveringGarments = visible;
            if (garmentToggle != null) garmentToggle.SetValueWithoutNotify(visible);
            ApplyCoveringVisibility();
            UpdateVisibleBounds(true);
            dirty = true;
            RequestRepaint();
        }

        public void SetProtectedFacesVisible(bool visible)
        {
            if (disposed) return;
            ShowProtectedFaces = visible;
            if (protectedToggle != null) protectedToggle.SetValueWithoutNotify(visible);
            if (coverOverlay != null)
            {
                coverOverlay.SetProtectedFacesVisible(visible);
                if (!coverOverlay.HasOverlay && lastCoverData != null &&
                    string.Equals(lastCoverSettingsKey, CurrentSettingsKey, StringComparison.Ordinal))
                    coverOverlay.Apply(lastCoverData, lastCoverSettingsKey);
            }
            dirty = true;
            RequestRepaint();
        }

        public void SettingsChanged()
        {
            if (disposed) return;
            revision++;
            dirty = true;
            EnsureAvatarCopy();
            if (mode == AvatarPreviewMode.Bones) ScheduleBonePlan();
            else if (mode == AvatarPreviewMode.CoveredFaces) ScheduleCoverAnalysis(debounce: true);
            RequestRepaint();
        }

        public void Refresh()
        {
            dirty = true;
            RequestRepaint();
        }

        public void SetViewIndex(int index)
        {
            if (disposed) return;
            SetView(Mathf.Clamp(index, 0, 2) * 90f);
        }

        private void SetView(float newYaw)
        {
            yaw = newYaw;
            pitch = 0f;
            UpdateFraming(ViewRect, true);
            dirty = true;
            RequestRepaint();
        }

        public void ResetView()
        {
            if (disposed) return;
            ReleasePointer();
            yaw = 0f;
            pitch = 0f;
            focus = bounds.center;
            UpdateFraming(ViewRect, false);
            dirty = true;
            RequestRepaint();
            ViewReset?.Invoke();
        }

        internal void ApplyOrbitDelta(Vector2 delta) =>
            AvatarPreviewNavigation.ApplyOrbit(ref yaw, ref pitch, delta);

        internal void ApplyPanDelta(Vector2 delta, float viewportHeight)
        {
            if (!copy) return;
            focus = AvatarPreviewNavigation.ApplyPan(focus, up, copy.transform.right, yaw, distance,
                viewportHeight, delta);
        }

        internal void ApplyZoomDelta(float wheelDeltaY)
        {
            distance = AvatarPreviewNavigation.ApplyZoom(distance, wheelDeltaY, minDistance, maxDistance);
            dirty = true;
            RequestRepaint();
        }

        private void RequestRepaint()
        {
            if (view != null && !disposed) view.MarkDirtyRepaint();
        }

        private void OnWheel(WheelEvent evt)
        {
            if (disposed || !copy) return;
            ApplyZoomDelta(evt.delta.y);
            evt.StopPropagation();
            evt.PreventDefault();
        }

        private static void OnContextClick(ContextClickEvent evt)
        {
            evt.StopPropagation();
            evt.PreventDefault();
        }

        private void Draw()
        {
            if (disposed || view == null) return;
            EnsureAvatarCopy();
            var rect = new Rect(0f, 0f, view.contentRect.width, view.contentRect.height);
            if (rect.width < 1f || rect.height < 1f) return;
            var currentEvent = Event.current;
            int controlId = GUIUtility.GetControlID(FocusType.Passive);
            HandleCameraInput(rect, controlId, currentEvent);
            if (!copy || preview == null)
            {
                if (currentEvent.type == EventType.Repaint)
                {
                    EditorGUI.DrawRect(rect, PreviewBackground());
                    var message = sourceAvatar ? strings.Unavailable : strings.ChooseAvatar;
                    GUI.Label(rect, message, EditorStyles.centeredGreyMiniLabel);
                }
                return;
            }
            if (currentEvent.type != EventType.Repaint) return;
            if (Mathf.Abs(rect.width - lastWidth) > 1f || Mathf.Abs(rect.height - lastHeight) > 1f)
            {
                lastWidth = rect.width;
                lastHeight = rect.height;
                UpdateFraming(rect, true);
                dirty = true;
            }
            var backgroundColor = PreviewBackground();
            EditorGUI.DrawRect(rect, backgroundColor);
            if (dirty) Render(rect, backgroundColor);
            if (renderedTexture) GUI.DrawTexture(rect, renderedTexture, ScaleMode.StretchToFill, false);
            boneOverlay?.Draw(rect, preview.camera);
            DrawOverlay?.Invoke(new AvatarPreviewDrawContext(rect, preview.camera));
        }

        private void Render(Rect rect, Color background)
        {
            if (preview == null || !copy) return;
            try
            {
                preview.camera.clearFlags = CameraClearFlags.Color;
                preview.camera.backgroundColor = background;
                AvatarPreviewNavigation.ComputeCamera(focus, up, copy.transform.right, forward, yaw, pitch,
                    distance, out var position, out var rotation);
                preview.camera.transform.position = position;
                preview.camera.transform.rotation = rotation;
                preview.BeginPreview(rect, GUIStyle.none);
                bool oldWireframe = GL.wireframe;
                try
                {
                    GL.wireframe = wireframe;
                    preview.Render(true);
                }
                finally
                {
                    GL.wireframe = oldWireframe;
                    renderedTexture = preview.EndPreview();
                }
                dirty = false;
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                SetStatusText(strings.Unavailable);
                dirty = false;
            }
        }

        private void HandleCameraInput(Rect rect, int controlId, Event currentEvent)
        {
            if (!copy) return;
            if (currentEvent.type == EventType.MouseDown && rect.Contains(currentEvent.mousePosition))
            {
                if (AvatarPreviewNavigation.IsResetClick(currentEvent.button, currentEvent.clickCount))
                {
                    ResetView();
                    currentEvent.Use();
                    return;
                }
                if (currentEvent.button == 0 || currentEvent.button == 1 || currentEvent.button == 2)
                {
                    pointer.Press(currentEvent.mousePosition, currentEvent.button);
                    pointerControlId = controlId;
                    GUIUtility.hotControl = controlId;
                    currentEvent.Use();
                }
            }
            else if (currentEvent.type == EventType.ContextClick && rect.Contains(currentEvent.mousePosition))
            {
                currentEvent.Use();
            }
            else if (currentEvent.type == EventType.MouseDrag && GUIUtility.hotControl == controlId &&
                     pointer.IsPressed)
            {
                pointer.Drag(currentEvent.delta);
                if (pointer.Button == 1) ApplyOrbitDelta(currentEvent.delta);
                else ApplyPanDelta(currentEvent.delta, rect.height);
                dirty = true;
                RequestRepaint();
                currentEvent.Use();
            }
            else if (currentEvent.type == EventType.MouseUp && GUIUtility.hotControl == controlId)
            {
                int releasedButton = pointer.Button;
                bool clicked = pointer.Release();
                pointerControlId = 0;
                GUIUtility.hotControl = 0;
                if (clicked && releasedButton == 0) HandleOverlayClick(currentEvent.mousePosition);
                currentEvent.Use();
            }
            else if (currentEvent.type == EventType.ScrollWheel && rect.Contains(currentEvent.mousePosition))
            {
                // Zoom is handled by the UI Toolkit WheelEvent callback on the container so an outer
                // ScrollView cannot steal wheel events; consume here without double-zooming.
                currentEvent.Use();
            }
            else if (currentEvent.type == EventType.MouseLeaveWindow && GUIUtility.hotControl == controlId)
            {
                ReleasePointer();
            }
            else if (currentEvent.type == EventType.MouseMove && HasPickTarget)
            {
                HandleOverlayHover(currentEvent.mousePosition);
            }
        }

        private bool HasPickTarget => boneOverlay != null || PickOverlay != null;

        private bool TryPick(Vector2 point, out int index)
        {
            if (boneOverlay != null) return boneOverlay.TryPick(point, out index);
            if (PickOverlay != null)
            {
                index = PickOverlay(point);
                return index >= 0;
            }
            index = -1;
            return false;
        }

        private void HandleOverlayClick(Vector2 position)
        {
            if (!HasPickTarget) return;
            int index;
            if (boneOverlay != null)
            {
                if (boneOverlay.TryPick(position, out index))
                {
                    boneOverlay.SetPinned(index);
                }
                else if (boneOverlay.Pinned >= 0)
                {
                    boneOverlay.ClearPinned();
                }
                RequestRepaint();
                return;
            }
            if (TryPick(position, out index))
            {
                pinnedOverlayIndex = index;
            }
            else
            {
                pinnedOverlayIndex = -1;
            }
            OverlayClicked?.Invoke(pinnedOverlayIndex);
            RequestRepaint();
        }

        private void HandleOverlayHover(Vector2 position)
        {
            int index;
            if (boneOverlay != null)
            {
                if (boneOverlay.TryPick(position, out index))
                {
                    if (boneOverlay.Hovered != index)
                    {
                        boneOverlay.SetHovered(index);
                        RequestRepaint();
                    }
                }
                else if (boneOverlay.Hovered >= 0)
                {
                    boneOverlay.SetHovered(-1);
                    RequestRepaint();
                }
                return;
            }
            if (TryPick(position, out index))
            {
                if (hoveredOverlayIndex != index)
                {
                    hoveredOverlayIndex = index;
                    RequestRepaint();
                }
            }
            else if (hoveredOverlayIndex >= 0)
            {
                hoveredOverlayIndex = -1;
                RequestRepaint();
            }
        }

        private void ReleasePointer()
        {
            pointer.Cancel();
            if (pointerControlId != 0 && GUIUtility.hotControl == pointerControlId)
                GUIUtility.hotControl = 0;
            pointerControlId = 0;
        }

        public bool RequestCoverAnalysisNow()
        {
            if (disposed || mode != AvatarPreviewMode.CoveredFaces || !copy || !sourceAvatar) return false;
            var config = CurrentConfig();
            if (config != null && !config.removeCoveredFaces) return false;
            CancelCoverStage();
            pendingCoverKey = null;
            coverRequestGeneration++;
            ScheduleCoverAnalysis(debounce: false, force: true);
            return true;
        }

        private void ScheduleCoverAnalysis(bool debounce = false, bool force = false)
        {
            if (disposed || mode != AvatarPreviewMode.CoveredFaces || !copy || !sourceAvatar) return;
            var config = CurrentConfig();
            if (config != null && !config.removeCoveredFaces)
            {
                CancelCoverStage();
                EditorApplication.delayCall -= RunPendingCoverAnalysis;
                coverRequestGeneration++;
                UnhookCoverDebounce();
                pendingCoverKey = null;
                lastCoverData = null;
                lastCoverSettingsKey = null;
                coverOverlay?.Clear();
                SetStatusText(strings.CoverDisabled);
                dirty = true;
                RequestRepaint();
                return;
            }

            string key = CurrentSettingsKey;
            if (!force && string.Equals(coverStageKey, key, StringComparison.Ordinal)) return;
            if (!force && string.Equals(lastCoverSettingsKey, key, StringComparison.Ordinal))
            {
                CancelCoverStage();
                coverRequestGeneration++;
                UnhookCoverDebounce();
                pendingCoverKey = null;
                if (lastCoverData != null) coverOverlay?.Apply(lastCoverData, key);
                return;
            }
            if (!force && string.Equals(pendingCoverKey, key, StringComparison.Ordinal)) return;

            EditorApplication.delayCall -= RunPendingCoverAnalysis;
            if (!string.Equals(coverStageKey, key, StringComparison.Ordinal)) CancelCoverStage();
            pendingCoverKey = key;
            coverRequestGeneration++;
            // Keep the last valid overlay and counts visible while the next result is computed.
            SetStatusText(strings.Analyzing);
            if (debounce)
            {
                coverAnalysisDeadline = EditorApplication.timeSinceStartup + CoverAnalysisDebounceSeconds;
                if (!coverDebounceHooked)
                {
                    coverDebounceHooked = true;
                    EditorApplication.update += PollDebouncedCoverAnalysis;
                }
            }
            else
            {
                UnhookCoverDebounce();
                EditorApplication.delayCall += RunPendingCoverAnalysis;
            }
            RequestRepaint();
        }

        private void UnhookCoverDebounce()
        {
            if (!coverDebounceHooked) return;
            coverDebounceHooked = false;
            EditorApplication.update -= PollDebouncedCoverAnalysis;
        }

        private void PollDebouncedCoverAnalysis()
        {
            if (disposed || !coverDebounceHooked)
            {
                UnhookCoverDebounce();
                return;
            }
            if (EditorApplication.timeSinceStartup < coverAnalysisDeadline) return;
            UnhookCoverDebounce();
            RunPendingCoverAnalysis();
        }

        private void RunPendingCoverAnalysis()
        {
            EditorApplication.delayCall -= RunPendingCoverAnalysis;
            if (disposed || string.IsNullOrEmpty(pendingCoverKey) || !copy || !sourceAvatar) return;
            int generation = coverRequestGeneration;
            string key = pendingCoverKey;
            pendingCoverKey = null;
            if (!string.Equals(key, CurrentSettingsKey, StringComparison.Ordinal))
            {
                ScheduleCoverAnalysis(debounce: true);
                return;
            }
            var config = CurrentConfig();
            if (config == null) return;
            CancelCoverStage();
            try
            {
                coverStageKey = key;
                coverStage = OccludedFaceRemover.OccludedFacePreviewStage.Begin(sourceAvatar, config,
                    collectDiagnostics: false);
                if (!coverStageHooked)
                {
                    coverStageHooked = true;
                    EditorApplication.update += PumpCoverAnalysis;
                }
                SetStatusText(strings.Analyzing);
                dirty = true;
                RequestRepaint();
            }
            catch (OperationCanceledException)
            {
                CancelCoverStage();
                SetStatusText(strings.AnalysisStopped);
                dirty = true;
                RequestRepaint();
            }
            catch (Exception error)
            {
                CancelCoverStage();
                Debug.LogException(error);
                SetStatusText(strings.AnalysisFailed);
                dirty = true;
                RequestRepaint();
            }
            if (coverStage != null && generation != coverRequestGeneration) CancelCoverStage();
        }

        private void PumpCoverAnalysis()
        {
            if (disposed || coverStage == null)
            {
                CancelCoverStage();
                return;
            }
            string currentKey = CurrentSettingsKey;
            if (!string.Equals(coverStageKey, currentKey, StringComparison.Ordinal))
            {
                CancelCoverStage();
                ScheduleCoverAnalysis(debounce: true);
                return;
            }
            bool complete;
            try
            {
                complete = coverStage.Advance(3.5);
            }
            catch (OperationCanceledException)
            {
                CancelCoverStage();
                SetStatusText(strings.AnalysisStopped);
                dirty = true;
                RequestRepaint();
                return;
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                CancelCoverStage();
                SetStatusText(strings.AnalysisFailed);
                dirty = true;
                RequestRepaint();
                return;
            }
            if (!complete)
            {
                SetStatusText(strings.Analyzing);
                RequestRepaint();
                return;
            }

            var completed = coverStage;
            string completedKey = coverStageKey;
            coverStage = null;
            coverStageKey = null;
            UnhookCoverPump();
            try
            {
                lastCoverData = completed.FaceData;
                lastCoverSettingsKey = completedKey;
                coverOverlay?.Apply(completed.FaceData, completedKey);
            }
            finally
            {
                completed.Dispose();
            }
            dirty = true;
            RequestRepaint();
        }

        private void UnhookCoverPump()
        {
            if (!coverStageHooked) return;
            coverStageHooked = false;
            EditorApplication.update -= PumpCoverAnalysis;
        }

        private void CancelCoverStage()
        {
            UnhookCoverPump();
            coverStage?.Dispose();
            coverStage = null;
            coverStageKey = null;
        }

        public bool RequestBonePreviewNow()
        {
            if (disposed || mode != AvatarPreviewMode.Bones || !copy) return false;
            CancelBoneStage();
            StartBoneStage(force: true);
            return true;
        }

        public void ClearBonePreview()
        {
            if (disposed) return;
            CancelBoneStage();
            bonePlanSettingsKey = null;
            BoneSummary = null;
            boneOverlay?.Clear();
            SetStatusText(strings.Controls);
            dirty = true;
            RequestRepaint();
            BonePlanChanged?.Invoke();
        }

        private void ScheduleBonePlan()
        {
            if (disposed || mode != AvatarPreviewMode.Bones || !copy || ConfigProvider == null) return;
            string key = BonePreviewKey();
            if (string.Equals(boneStageKey, key, StringComparison.Ordinal)) return;
            if (boneStage != null) CancelBoneStage();
            if (boneStage == null && string.Equals(bonePlanSettingsKey, CurrentSettingsKey, StringComparison.Ordinal))
                return;
            bonePlanDeadline = EditorApplication.timeSinceStartup + BonePlanDebounceSeconds;
            if (!boneDebounceHooked)
            {
                boneDebounceHooked = true;
                EditorApplication.update += PollDebouncedBonePlan;
            }
        }

        private void PollDebouncedBonePlan()
        {
            if (disposed || !boneDebounceHooked)
            {
                UnhookBoneDebounce();
                return;
            }
            if (EditorApplication.timeSinceStartup < bonePlanDeadline) return;
            UnhookBoneDebounce();
            StartBoneStage(force: false);
        }

        private void UnhookBoneDebounce()
        {
            if (!boneDebounceHooked) return;
            boneDebounceHooked = false;
            EditorApplication.update -= PollDebouncedBonePlan;
        }

        private string BonePreviewKey() =>
            (copy ? copy.GetInstanceID().ToString(CultureInfo.InvariantCulture) : "0") +
            "|" + CurrentSettingsKey;

        private void StartBoneStage(bool force)
        {
            if (disposed || mode != AvatarPreviewMode.Bones || !copy) return;
            var config = CurrentConfig();
            if (config == null) return;
            string key = BonePreviewKey();
            if (!force && string.Equals(boneStageKey, key, StringComparison.Ordinal)) return;
            if (!force && boneStage == null &&
                string.Equals(bonePlanSettingsKey, CurrentSettingsKey, StringComparison.Ordinal)) return;
            CancelBoneStage();
            try
            {
                boneStageKey = key;
                boneStage = new BoneMergeOptimizer.PreviewStage(copy, config);
                if (!boneStageHooked)
                {
                    boneStageHooked = true;
                    EditorApplication.update += PumpBoneStage;
                }
                SetStatusText(strings.Analyzing);
                dirty = true;
                RequestRepaint();
            }
            catch (OperationCanceledException)
            {
                CancelBoneStage();
                SetStatusText(strings.AnalysisStopped);
                dirty = true;
                RequestRepaint();
            }
            catch (Exception error)
            {
                CancelBoneStage();
                Debug.LogException(error);
                SetStatusText(strings.BoneFailed);
                dirty = true;
                RequestRepaint();
            }
        }

        private void PumpBoneStage()
        {
            if (disposed || boneStage == null || !copy)
            {
                CancelBoneStage();
                return;
            }
            string currentKey = BonePreviewKey();
            if (!string.Equals(boneStageKey, currentKey, StringComparison.Ordinal))
            {
                CancelBoneStage();
                ScheduleBonePlan();
                return;
            }
            bool complete;
            try
            {
                complete = boneStage.Advance(4.0);
            }
            catch (OperationCanceledException)
            {
                CancelBoneStage();
                SetStatusText(strings.AnalysisStopped);
                dirty = true;
                RequestRepaint();
                return;
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                CancelBoneStage();
                SetStatusText(strings.BoneFailed);
                dirty = true;
                RequestRepaint();
                return;
            }
            if (!complete)
            {
                SetStatusText(strings.Analyzing);
                RequestRepaint();
                return;
            }

            var completed = boneStage;
            boneStage = null;
            boneStageKey = null;
            UnhookBonePump();
            try
            {
                ApplyBonePlan(completed.Result);
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                BoneSummary = null;
                boneOverlay?.Clear();
                SetStatusText(strings.BoneFailed);
            }
            finally
            {
                completed.Dispose();
            }
            dirty = true;
            RequestRepaint();
            BonePlanChanged?.Invoke();
        }

        private void UnhookBonePump()
        {
            if (!boneStageHooked) return;
            boneStageHooked = false;
            EditorApplication.update -= PumpBoneStage;
        }

        private void ApplyBonePlan(BoneMergePreview plan)
        {
            if (plan == null) throw new InvalidOperationException("Bone preview returned no plan.");
            boneOverlay?.SetPlan(plan, AvatarPreviewBoneSettings.FromConfig(CurrentConfig()));
            bonePlanSettingsKey = CurrentSettingsKey;
            var merges = new List<string>();
            if (plan.merges != null) merges.AddRange(plan.merges);
            var notes = new List<string>();
            if (plan.notes != null) notes.AddRange(plan.notes);
            BoneSummary = new AvatarBonePreviewSummary(plan.skinBones, plan.safeCandidates,
                plan.plannedMerges, plan.estimatedBones, merges, notes, isStale: false);
            UpdateBoneStatus();
            boneOverlay?.UpdateDetails();
            dirty = true;
            RequestRepaint();
        }

        private void CancelBoneStage()
        {
            UnhookBonePump();
            boneStage?.Dispose();
            boneStage = null;
            boneStageKey = null;
        }

        private void CancelDebouncedUpdates()
        {
            coverRequestGeneration++;
            CancelCoverStage();
            CancelBoneStage();
            EditorApplication.delayCall -= RunPendingCoverAnalysis;
            UnhookCoverDebounce();
            UnhookBoneDebounce();
            pendingCoverKey = null;
        }

        private void ReleaseAvatarCopy()
        {
            ReleasePointer();
            CancelDebouncedUpdates();
            boneOverlay?.Clear();
            coverOverlay?.Clear();
            lastCoverData = null;
            lastCoverSettingsKey = null;
            bonePlanSettingsKey = null;
            BoneSummary = null;
            renderersById.Clear();
            copyRenderers = Array.Empty<Renderer>();
            originalRendererEnabled = Array.Empty<bool>();
            coveringRenderer = Array.Empty<bool>();
            reducedMeshes.Clear();
            if (preview != null)
            {
                try { preview.Cleanup(); }
                catch (Exception error) { Debug.LogException(error); }
                preview = null;
            }
            renderedTexture = null;
            if (copy) UnityEngine.Object.DestroyImmediate(copy);
            copy = null;
            dirty = true;
            lastWidth = lastHeight = -1f;
        }

        private static Color PreviewBackground() => EditorGUIUtility.isProSkin
            ? new Color(0.11f, 0.12f, 0.14f, 1f)
            : new Color(0.86f, 0.88f, 0.9f, 1f);

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            AssemblyReloadEvents.beforeAssemblyReload -= Dispose;
            EditorApplication.quitting -= Dispose;
            CancelDebouncedUpdates();
            ReleasePointer();
            if (view != null) view.onGUIHandler = null;
            ReleaseAvatarCopy();
            coverOverlay?.Dispose();
            boneOverlay?.Dispose();
            if (status != null) status.text = string.Empty;
            if (boneDetails != null) boneDetails.text = string.Empty;
            ActiveInstanceCount = Math.Max(0, ActiveInstanceCount - 1);
        }
    }
}
