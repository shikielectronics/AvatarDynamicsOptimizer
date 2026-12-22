using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SHIKI.ADO;
using SHIKI.AvatarOptimization;
using SHIKI.AvatarOptimization.Pipeline.Passes;
using SHIKI.AvatarOptimization.Safety;
using SHIKI.AvatarOptimization.UI;
using SHIKI.UI;
using SHIKI.UI.Icons;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace SHIKI.ADO.Editor
{
    public sealed class AdoWindow : EditorWindow
    {
        private enum AdoPage
        {
            Overview,
            Polygons,
            CoveredFaces,
            Bones,
            Structure,
            Meshes,
            TargetRank,
            Safety,
            Report
        }

        private static readonly string[] PageIds =
        {
            "Overview", "Polygons", "CoveredFaces", "Bones", "Structure",
            "Meshes", "TargetRank", "Safety", "Report"
        };

        private static readonly string[] PlatformKeys =
        {
            "platform_pc", "platform_android", "platform_cluster", "platform_custom"
        };

        private static readonly string[] RankKeys =
        {
            "rank_excellent", "rank_good", "rank_medium", "rank_poor"
        };

        private ShikiAppShell shell;
        private ShikiSidebar sidebar;
        private ShikiStatusBar statusBar;
        private ShikiAvatarChip avatarChip;
        private ShikiIconButton languageButton;
        private Label languageCode;
        private ShikiButton attachButton;
        private ShikiButton optimizeButton;
        private GameObject targetAvatar;
        private AdoProfileData profile = new AdoProfileData();
        private OptimizationReport lastReport;
        private AvatarReferenceGraph lastGraph;
        private AvatarMetricsSnapshot cachedMetrics;
        private GameObject metricsAvatar;
        private CoreAvatarAnalyzer.MetricsScan metricsScan;
        private double metricsScanDeadline;
        private bool metricsScanPending;
        private VisualElement overviewStatsHost;
        private VisualElement targetBudgetMetricsHost;
        private PerformanceRankBudget targetBudget;
        private AdoPage currentPage = AdoPage.Overview;
        private AvatarPreviewPanel previewPanel;
        private AvatarPreviewBoneView bonePreviewView = AvatarPreviewBoneView.Before;
        private bool showAlwaysKeptBones;
        private AdoPolygonPreview polygonPreview;
        private CancellationTokenSource runCts;
        private AdoStandaloneBuilder.StagedCopyOperation standaloneOperation;
        private double standaloneStatusTime;
        private AutoBudgetPlanResult lastPlan;
        private AdoWindowState state;
        private bool working;
        private bool sidebarCollapsed;
        private string progressStage;
        private float? progressFraction;
        private string observedLanguage;
        private double saveDeadline;
        private bool saveQueued;
        private string lastStatusText;
        private ShikiStatus lastStatus = ShikiStatus.Ok;
        private readonly PreviewTaskScheduler analysisScheduler = new PreviewTaskScheduler(0.22);
        private readonly PreviewTaskScheduler planScheduler = new PreviewTaskScheduler(0.14);
        private AvatarReferenceGraph.BuildScan analysisScan;
        private string analysisScanKey;
        private bool analysisRequestPending;
        private float analysisProgress;
        private double analysisNotifyTime;
        private string analysisError;
        private string graphKey;
        private int observedHierarchyRevision;
        private VisualElement safetyHost;
        private Label safetyStatus;
        private AdoAutoBudgetPlanner.PlanScan planScan;
        private string planScanKey;
        private string lastPlanKey;
        private bool planRequestPending;
        private float planProgress;
        private double planNotifyTime;
        private string planError;
        private ShikiButton autoPlanButton;
        private Label autoPlanStatus;
        private VisualElement planResultHost;

        [MenuItem("Tools/SHIKI Avatar Tools/Avatar Dynamics Optimizer")]
        public static void Open() => GetWindow<AdoWindow>().Show();

        public static void OpenWithAvatar(GameObject avatar)
        {
            var win = GetWindow<AdoWindow>();
            win.SetAvatar(avatar);
            win.Show();
        }

        private static string T(string key) => AdoLocalizer.Get(key);
        private static string F(string key, params object[] args) => AdoLocalizer.Format(key, args);

        private static string PackageFolder
        {
            get
            {
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(AdoWindow).Assembly);
                if (package != null) return package.assetPath;
                var definition = UnityEditor.Compilation.CompilationPipeline
                    .GetAssemblyDefinitionFilePathFromAssemblyName(typeof(AdoWindow).Assembly.GetName().Name);
                return Path.GetDirectoryName(Path.GetDirectoryName(definition ?? "")) ?? "";
            }
        }

        private static string PackageVersion
        {
            get
            {
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(AdoWindow).Assembly);
                return package != null ? package.version : "1.0.0-beta.1";
            }
        }

        private void OnEnable()
        {
            minSize = new Vector2(520, 320);
            titleContent = new GUIContent(T("window"));
            state = AdoWindowState.instance;
            state.EnsureInitialized();
            profile = state.profile;
            targetAvatar = state.ResolveAvatar();
            observedHierarchyRevision = ComputeTargetHierarchyRevision();
            currentPage = (AdoPage)Mathf.Clamp(state.page, 0, PageIds.Length - 1);
            sidebarCollapsed = state.sidebarCollapsed;
            observedLanguage = AdoLocalizer.Setting;
            EditorApplication.update -= PollMetrics;
            EditorApplication.update += PollMetrics;
            EditorApplication.hierarchyChanged -= OnHierarchyChanged;
            EditorApplication.hierarchyChanged += OnHierarchyChanged;
        }

        private void OnDisable()
        {
            CancelRun();
            DisposePreview();
            CancelAnalysisScan();
            CancelAutoPlanScan();
            analysisScheduler.Dispose();
            planScheduler.Dispose();
            EditorApplication.update -= PollMetrics;
            EditorApplication.hierarchyChanged -= OnHierarchyChanged;
            ClearMetrics();
            if (saveQueued) SaveState();
            EditorApplication.update -= PollSave;
            saveQueued = false;
            analysisError = null;
            planError = null;
            graphKey = null;
            planScanKey = null;
            lastPlanKey = null;
            lastGraph = null;
            lastPlan = null;
            safetyHost = null;
            safetyStatus = null;
            autoPlanButton = null;
            autoPlanStatus = null;
            planResultHost = null;
            state = null;
            shell = null;
            avatarChip = null;
            initialized = false;
        }

        private void OnLostFocus()
        {
            if (saveQueued) SaveState();
        }

        private void OnFocus()
        {
            if (shell == null || working) return;
            if (observedLanguage != AdoLocalizer.Setting)
            {
                sidebarCollapsed = shell.Sidebar.UserCollapsed;
                BuildUi();
                return;
            }
            if (targetAvatar == null && state != null)
            {
                var resolved = state.ResolveAvatar();
                if (resolved && resolved != targetAvatar)
                {
                    SetAvatar(resolved);
                }
            }
        }

        private bool initialized;

        public void CreateGUI()
        {
            initialized = true;
            BuildUi();
        }

        private void SetAvatar(GameObject avatar)
        {
            if (targetAvatar == avatar) return;
            CancelRun();
            DisposePreview();
            targetAvatar = avatar;
            ResetMetrics(avatar);
            lastReport = null;
            InvalidateAnalysis(false);
            InvalidateAutoPlan();
            observedHierarchyRevision = ComputeTargetHierarchyRevision();
            lastPlan = null;
            if (state == null)
            {
                state = AdoWindowState.instance;
                state.EnsureInitialized();
            }
            state.SetAvatar(avatar);
            if (avatar)
            {
                var component = AdoRunner.FindOptimizerComponent(avatar);
                if (component != null && component.profile != null)
                {
                    state.profile = JsonUtility.FromJson<AdoProfileData>(JsonUtility.ToJson(component.profile));
                    profile = state.profile;
                }
            }
            QueueStateSave();
            BuildUi();
        }

        private void RefreshAnalysis()
        {
            InvalidateAnalysis(false);
            RequestAnalysis();
        }

        private string AnalysisKey() => targetAvatar
            ? targetAvatar.GetInstanceID() + "|" + (profile.conservativeReferenceProtection ? 1 : 0)
            : null;

        private bool IsAnalysisKeyCurrent(string key) =>
            targetAvatar && !string.IsNullOrEmpty(key) &&
            string.Equals(key, AnalysisKey(), StringComparison.Ordinal);

        private void RequestAnalysis(bool debounce = true)
        {
            if (!targetAvatar)
            {
                CancelAnalysisScan();
                lastGraph = null;
                graphKey = null;
                analysisError = null;
                RenderSafetyState();
                return;
            }

            string key = AnalysisKey();
            if (lastGraph != null && string.Equals(key, graphKey, StringComparison.Ordinal))
            {
                RenderSafetyState();
                return;
            }
            if (string.Equals(key, analysisScanKey, StringComparison.Ordinal) &&
                (analysisScan != null || analysisRequestPending))
            {
                RenderSafetyState();
                return;
            }

            CancelAnalysisScan();
            lastGraph = null;
            graphKey = null;
            analysisScanKey = key;
            analysisRequestPending = true;
            analysisProgress = 0f;
            analysisError = null;
            RenderSafetyState();
            if (debounce) analysisScheduler.Schedule(_ => StartAnalysisScan(key));
            else StartAnalysisScan(key);
        }

        private void StartAnalysisScan(string key)
        {
            analysisRequestPending = false;
            if (state == null || !IsAnalysisKeyCurrent(key))
            {
                if (string.Equals(key, analysisScanKey, StringComparison.Ordinal))
                    analysisScanKey = null;
                RenderSafetyState();
                return;
            }

            try
            {
                analysisScan = AvatarReferenceGraph.CreateBuild(targetAvatar,
                    profile.conservativeReferenceProtection);
                analysisProgress = 0f;
            }
            catch (Exception error)
            {
                analysisScan = null;
                analysisScanKey = null;
                analysisError = error.Message;
                Debug.LogException(error);
            }
            RenderSafetyState();
        }

        private void CancelAnalysisScan()
        {
            analysisScheduler.Cancel();
            if (analysisScan != null)
            {
                analysisScan.Cancel();
                analysisScan = null;
            }
            analysisRequestPending = false;
            analysisScanKey = null;
        }

        private void InvalidateAnalysis(bool requestIfVisible)
        {
            CancelAnalysisScan();
            lastGraph = null;
            graphKey = null;
            analysisError = null;
            analysisProgress = 0f;
            if (requestIfVisible && currentPage == AdoPage.Safety) RequestAnalysis();
            else RenderSafetyState();
            UpdateSidebarIndicators();
        }

        private void PollAnalysisScan()
        {
            if (analysisScan == null) return;
            try
            {
                bool done = analysisScan.Step();
                analysisProgress = analysisScan.Progress;
                if (!done)
                {
                    if (EditorApplication.timeSinceStartup - analysisNotifyTime >= 0.08d)
                    {
                        analysisNotifyTime = EditorApplication.timeSinceStartup;
                        UpdateSafetyStatus();
                    }
                    return;
                }

                var scan = analysisScan;
                analysisScan = null;
                if (!scan.IsCancelled && scan.IsComplete && IsAnalysisKeyCurrent(analysisScanKey))
                {
                    lastGraph = scan.Graph;
                    graphKey = analysisScanKey;
                    analysisError = null;
                    analysisProgress = 1f;
                }
            }
            catch (Exception error)
            {
                analysisScan = null;
                analysisError = error.Message;
                Debug.LogException(error);
            }

            analysisScanKey = null;
            analysisRequestPending = false;
            RenderSafetyState();
            UpdateSidebarIndicators();
        }

        private static string WorkingText(float progress) =>
            T("status_working") + " " + Mathf.RoundToInt(Mathf.Clamp01(progress) * 100f) + "%";

        private void UpdateSafetyStatus()
        {
            if (safetyStatus == null) return;
            if (analysisScan != null || analysisRequestPending)
            {
                safetyStatus.style.display = DisplayStyle.Flex;
                safetyStatus.text = WorkingText(analysisProgress);
            }
            else if (!string.IsNullOrEmpty(analysisError))
            {
                safetyStatus.style.display = DisplayStyle.Flex;
                safetyStatus.text = F("status_failed", analysisError);
            }
            else
            {
                safetyStatus.style.display = DisplayStyle.None;
                safetyStatus.text = string.Empty;
            }
        }

        private void RenderSafetyState()
        {
            UpdateSafetyStatus();
            if (safetyHost == null) return;
            safetyHost.Clear();
            if (!targetAvatar)
            {
                safetyHost.Add(new Label(T("status_choose_avatar")));
                return;
            }
            if (lastGraph == null)
            {
                if (analysisScan != null || analysisRequestPending) return;
                safetyHost.Add(new Label(T("safety_empty")));
                return;
            }

            int count = lastGraph.AllProtections.Count;
            int dynamicCount = lastGraph.DynamicCoverExclusions.Count;
            int unresolved = lastGraph.UnresolvedEntries.Count;
            safetyHost.Add(new Label(F("safety_summary", count, dynamicCount, unresolved)));
            if (count == 0 && dynamicCount == 0 && unresolved == 0)
            {
                safetyHost.Add(new Label(T("safety_empty")));
                return;
            }

            var card = new ShikiCard(null);
            card.Header.style.display = DisplayStyle.None;
            card.AddToClassList("ado-surface");
            card.AddToClassList("ado-safety-card");
            var list = new ScrollView { name = "ado-safety-list" };
            list.AddToClassList("ado-safety-list");
            foreach (var entry in lastGraph.DynamicCoverExclusions)
            {
                var target = entry.Key;
                list.Add(SafetyRow("DynamicOutfit", ShikiBadgeVariant.Accent,
                    (target ? target.name : "null") + " - " + entry.Value, target));
            }
            foreach (var entry in lastGraph.UnresolvedEntries)
            {
                list.Add(SafetyRow("Unresolved", ShikiBadgeVariant.Warning,
                    entry.Source + " - " + entry.Reason, entry.Context));
            }
            foreach (var entry in lastGraph.AllProtections)
            {
                list.Add(SafetyRow(entry.Confidence.ToString(), ShikiBadgeVariant.Neutral,
                    entry.Scope + ": " + entry.Source + " - " + entry.Reason, entry.Target));
            }
            card.Body.Add(list);
            safetyHost.Add(card);
        }

        private static VisualElement SafetyRow(string tag, ShikiBadgeVariant variant, string text, UnityEngine.Object ping)
        {
            var row = new Button(() =>
            {
                if (ping) EditorGUIUtility.PingObject(ping);
            });
            row.AddToClassList("ado-safety-row");
            var badge = new ShikiBadge(tag, variant);
            badge.AddToClassList("ado-safety-row__tag");
            row.Add(badge);
            var label = new Label(text) { pickingMode = PickingMode.Ignore };
            label.AddToClassList("ado-safety-row__text");
            row.Add(label);
            return row;
        }

        private void ResetMetrics(GameObject avatar)
        {
            CancelMetricsScan();
            metricsAvatar = avatar;
            cachedMetrics = null;
            metricsScanPending = avatar != null;
            metricsScanDeadline = 0d;
        }

        private void EnsureMetrics()
        {
            if (!targetAvatar)
            {
                if (metricsAvatar != null || cachedMetrics != null) ClearMetrics();
                return;
            }
            if (metricsAvatar != targetAvatar) ResetMetrics(targetAvatar);
            else if (metricsScan == null && cachedMetrics == null && !metricsScanPending)
            {
                metricsScanPending = true;
                metricsScanDeadline = 0d;
            }
        }

        private void CancelMetricsScan()
        {
            if (metricsScan == null) return;
            metricsScan.Cancel();
            metricsScan = null;
        }

        private void ClearMetrics()
        {
            CancelMetricsScan();
            metricsAvatar = null;
            cachedMetrics = null;
            metricsScanPending = false;
            metricsScanDeadline = 0d;
        }

        private int ComputeTargetHierarchyRevision()
        {
            if (!targetAvatar) return 0;
            var transforms = targetAvatar.GetComponentsInChildren<Transform>(true);
            var components = targetAvatar.GetComponentsInChildren<Component>(true);
            int hash = 17;
            hash = hash * 31 + transforms.Length;
            for (int i = 0; i < transforms.Length; i++)
            {
                var transform = transforms[i];
                hash = hash * 31 + (transform ? transform.GetInstanceID() : 0);
            }
            hash = hash * 31 + components.Length;
            for (int i = 0; i < components.Length; i++)
            {
                var component = components[i];
                hash = hash * 31 + (component ? component.GetInstanceID() : 0);
            }
            return hash;
        }

        private void OnHierarchyChanged()
        {
            int revision = ComputeTargetHierarchyRevision();
            bool targetChanged = revision != observedHierarchyRevision;
            observedHierarchyRevision = revision;
            if (!targetAvatar)
            {
                if (metricsAvatar != null || cachedMetrics != null) ClearMetrics();
                InvalidateAnalysis(false);
                InvalidateAutoPlan();
                return;
            }
            if (targetChanged)
            {
                InvalidateAnalysis(true);
                InvalidateAutoPlan();
            }
            if (metricsAvatar != targetAvatar) ResetMetrics(targetAvatar);
            CancelMetricsScan();
            metricsScanPending = true;
            metricsScanDeadline = EditorApplication.timeSinceStartup + 0.25d;
        }

        private void PollMetrics()
        {
            PollAnalysisScan();
            PollAutoPlanScan();
            if (!targetAvatar)
            {
                if (metricsScanPending || metricsScan != null || metricsAvatar != null) ClearMetrics();
                return;
            }
            if (metricsAvatar != targetAvatar) ResetMetrics(targetAvatar);

            if (metricsScanPending)
            {
                if (EditorApplication.timeSinceStartup < metricsScanDeadline) return;
                metricsScanPending = false;
                metricsScan = CoreAvatarAnalyzer.CreateScan(targetAvatar);
            }
            if (metricsScan == null) return;
            if (!metricsScan.Step(8, 16, 64)) return;

            var scan = metricsScan;
            metricsScan = null;
            if (!scan.IsComplete) return;
            cachedMetrics = scan.Snapshot;
            RefreshMetricViews();
        }

        private void RefreshMetricViews()
        {
            UpdateAvatarChip();
            if (overviewStatsHost != null)
            {
                overviewStatsHost.Clear();
                overviewStatsHost.Add(BuildOverviewStats());
            }
            PopulateTargetRankMetrics(targetBudgetMetricsHost);
        }

        private void PopulateTargetRankMetrics(VisualElement parent)
        {
            if (parent == null || targetBudget == null) return;
            parent.Clear();
            var metrics = cachedMetrics ?? new AvatarMetricsSnapshot();
            foreach (var status in targetBudget.Evaluate(metrics))
            {
                string metric = MetricLabel(status.Kind);
                string current = status.Kind == AdoMetricKind.TextureMemoryMB
                    ? $"{status.Current:F1} MB" : $"{status.Current:N0}";
                string limit = status.Kind == AdoMetricKind.TextureMemoryMB
                    ? $"{status.Limit:F0} MB" : $"{status.Limit:N0}";
                var row = new VisualElement();
                row.AddToClassList("ado-budget-row");
                var top = new VisualElement();
                top.AddToClassList("ado-budget-row__top");
                var name = new Label(metric);
                name.AddToClassList("ado-budget-row__label");
                top.Add(name);
                var value = new Label(current + " / " + limit);
                value.AddToClassList("ado-budget-row__value");
                value.AddToClassList(status.Exceeds ? "ado-metric--over" : "ado-metric--ok");
                value.tooltip = status.Exceeds
                    ? F("metric_over", metric, current, limit)
                    : F("metric_ok", metric, current, limit);
                top.Add(value);
                row.Add(top);
                float ratio = status.Limit > 0f ? status.Current / status.Limit : 0f;
                var bar = new VisualElement();
                bar.AddToClassList("ado-stat__bar");
                var fill = new VisualElement();
                fill.AddToClassList("ado-stat__bar-fill");
                fill.AddToClassList(ratio > 1f ? "ado-stat__bar-fill--over"
                    : ratio > 0.85f ? "ado-stat__bar-fill--warn" : "ado-stat__bar-fill--ok");
                fill.style.width = Length.Percent(Mathf.Clamp(ratio, 0.02f, 1f) * 100f);
                bar.Add(fill);
                row.Add(bar);
                parent.Add(row);
            }
        }

        private void BuildUi()
        {
            if (!initialized) return;
            CancelRun();
            DisposePreview();
            overviewStatsHost = null;
            targetBudgetMetricsHost = null;
            targetBudget = null;
            safetyHost = null;
            safetyStatus = null;
            autoPlanButton = null;
            autoPlanStatus = null;
            planResultHost = null;
            var root = rootVisualElement;
            root.Clear();
            ShikiPanel.Attach(root, AdoLocalizer.PanelLanguage);
            root.style.flexGrow = 1;
            var style = AssetDatabase.LoadAssetAtPath<StyleSheet>(
                (PackageFolder + "/Editor/AdoWindow.uss").Replace('\\', '/'));
            if (style != null && !root.styleSheets.Contains(style)) root.styleSheets.Add(style);

            var sidebarElement = new ShikiSidebar(T("sidebar_toggle"), T("collapse"))
            {
                Collapsed = sidebarCollapsed
            };
            sidebar = sidebarElement;
            shell = new ShikiAppShell(T("product"), PackageVersion, sidebarElement);
            shell.AddToClassList("ado-window");
            shell.RegisterCallback<GeometryChangedEvent>(evt =>
            {
                shell.EnableInClassList("ado-window--narrow", evt.newRect.width < 880);
                shell.EnableInClassList("ado-window--compact", evt.newRect.width < 800);
                shell.EnableInClassList("ado-window--tiny", evt.newRect.width < 620);
            });
            root.Add(shell);

            BuildHeader();
            BuildSidebar();
            BuildFooter();
            // A quiet living backdrop behind the page; the sidebar and header stay flat.
            shell.MainContent.parent.Insert(0, new ShikiAmbientBackground
                { name = "ado-ambient-background", Intensity = 0.8f });
            BuildPageContent();
            UpdateStatus();
        }

        private void BuildHeader()
        {
            avatarChip = new ShikiAvatarChip(OpenAvatarPicker) { name = "ado-avatar-chip" };
            avatarChip.RegisterCallback<DragUpdatedEvent>(evt =>
            {
                if (!DraggedAvatar()) return;
                DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
                evt.StopPropagation();
            });
            avatarChip.RegisterCallback<DragPerformEvent>(evt =>
            {
                var avatar = DraggedAvatar();
                if (!avatar) return;
                DragAndDrop.AcceptDrag();
                SetAvatar(avatar);
                evt.StopPropagation();
            });
            UpdateAvatarChip();
            shell.HeaderCenter.Add(avatarChip);

            int selectedLanguage = AdoLocalizer.SelectedIndex;
            var language = new VisualElement { name = "ado-language" };
            language.AddToClassList("ado-language");
            language.tooltip = F("language", ShikiLanguage.Name(selectedLanguage));
            languageButton = new ShikiIconButton(T("language"), "globe", OpenLanguageMenu)
                { name = "ado-language-menu" };
            language.Add(languageButton);
            languageCode = new Label(ShikiLanguage.LanguageCode(selectedLanguage));
            languageCode.AddToClassList("ado-language__code");
            languageCode.tooltip = ShikiLanguage.Name(selectedLanguage);
            languageCode.pickingMode = PickingMode.Position;
            languageCode.RegisterCallback<ClickEvent>(_ => OpenLanguageMenu());
            language.Add(languageCode);
            shell.HeaderRight.Add(language);

            var theme = new ShikiIconButton(T("theme"), "sun", CycleTheme) { name = "ado-theme" };
            shell.HeaderRight.Add(theme);
            var help = new ShikiIconButton(T("help"), "help");
            help.clicked += () => OpenHelpMenu(help);
            shell.HeaderRight.Add(help);
            observedLanguage = AdoLocalizer.Setting;
        }

        private void BuildSidebar()
        {
            var optimize = sidebar.AddGroup(T("group_optimize"));
            var inspect = sidebar.AddGroup(T("group_inspect"));
            Add(optimize, AdoPage.Overview, "page_overview", "home");
            Add(optimize, AdoPage.Polygons, "page_polygons", "triangle");
            Add(optimize, AdoPage.CoveredFaces, "page_coveredfaces", "eye-off");
            Add(optimize, AdoPage.Bones, "page_bones", "bone");
            Add(optimize, AdoPage.Structure, "page_structure", "layers");
            Add(optimize, AdoPage.Meshes, "page_meshes", "box");
            Add(optimize, AdoPage.TargetRank, "page_targetrank", "sparkles");
            Add(inspect, AdoPage.Safety, "page_safety", "shield");
            Add(inspect, AdoPage.Report, "page_report", "list");

            sidebar.ItemActivated += id =>
            {
                if (Enum.TryParse(id, true, out AdoPage parsed)) SelectPage(parsed);
            };
            sidebar.Select(currentPage.ToString());
            UpdateSidebarIndicators();

            void Add(VisualElement group, AdoPage target, string labelKey, string icon) =>
                sidebar.AddItem(group, target.ToString(), T(labelKey), icon);
        }

        private void BuildFooter()
        {
            statusBar = new ShikiStatusBar(T("cancel"));
            attachButton = new ShikiButton(T("action_attach"), ShikiButtonVariant.Secondary,
                onClick: AttachComponent);
            attachButton.tooltip = T("action_attach_desc");
            optimizeButton = new ShikiButton(T("action_optimize"), ShikiButtonVariant.Primary,
                ShikiButtonSize.Lg, new SvgIcon("play"), RunStandalone);
            optimizeButton.tooltip = T("action_optimize_desc");
            statusBar.Actions.Add(attachButton);
            statusBar.Actions.Add(optimizeButton);
            shell.StatusBarSlot.Add(statusBar);
        }

        private void BuildPageContent()
        {
            var body = shell.MainContent.contentContainer;
            body.Clear();
            var content = new VisualElement();
            content.AddToClassList("ado-page");
            body.Add(content);
            switch (currentPage)
            {
                case AdoPage.Overview:
                    BuildOverview(content);
                    break;
                case AdoPage.Polygons:
                    BuildOptimizationPage(content, BuildPolygonsSettings);
                    break;
                case AdoPage.CoveredFaces:
                    BuildOptimizationPage(content, BuildCoveredFacesSettings);
                    break;
                case AdoPage.Bones:
                    BuildOptimizationPage(content, BuildBonesSettings);
                    break;
                case AdoPage.Structure:
                    BuildOptimizationPage(content, BuildStructureSettings);
                    break;
                case AdoPage.Meshes:
                    BuildOptimizationPage(content, BuildMeshesSettings);
                    break;
                case AdoPage.TargetRank:
                    BuildTargetRankPanel(content);
                    break;
                case AdoPage.Safety:
                    BuildSafetyPanel(content);
                    break;
                case AdoPage.Report:
                    BuildReportPanel(content);
                    break;
            }
            UpdateStatus();
        }

        private void BuildOverview(VisualElement content)
        {
            Heading(content, T("page_overview"), T("desc_overview"));
            content.Add(AdoOverviewView.BuildSummary(AdoExecutionGuard.IsNdmfActive, profile, lastReport, T));
            overviewStatsHost = new VisualElement { name = "ado-overview-stats" };
            overviewStatsHost.Add(BuildOverviewStats());
            content.Add(overviewStatsHost);
        }

        private VisualElement BuildOverviewStats() => AdoOverviewView.BuildStats(
            targetAvatar ? cachedMetrics : null, lastReport?.after, CurrentBudget(), T,
            id => { if (Enum.TryParse(id, true, out AdoPage target)) SelectPage(target); });

        private PerformanceRankBudget CurrentBudget()
        {
            var rankProfile = PerformanceRankProfile.CreateDefault();
            var platform = (AdoPerformancePlatform)Mathf.Clamp(profile.targetPlatform, 0, 3);
            var custom = platform == AdoPerformancePlatform.Custom ? rankProfile.custom : null;
            return custom ?? rankProfile.GetBudget(platform,
                (AdoPerformanceRank)Mathf.Clamp(profile.targetRank, 0, 3), profile.clusterVrm1);
        }

        private void BuildOptimizationPage(VisualElement content, Action<VisualElement> buildSettings)
        {
            content.AddToClassList("ado-page--optimization");
            var layout = new VisualElement { name = "ado-optimization-layout" };
            layout.AddToClassList("ado-optimization-layout");
            var settings = new ShikiScrollArea { name = "ado-optimization-settings" };
            settings.AddToClassList("ado-optimization-settings");
            settings.contentContainer.AddToClassList("ado-optimization-settings-content");
            settings.contentContainer.style.flexGrow = 1f;
            settings.contentContainer.style.width = Length.Percent(100f);

            var pane = new ShikiCard(T("preview_title")) { name = "ado-optimization-preview" };
            pane.AddToClassList("ado-optimization-preview");
            pane.Body.AddToClassList("ado-optimization-preview-body");
            var toolbar = pane.HeaderActions;
            toolbar.AddToClassList("ado-optimization-preview-toolbar");

            var mode = PreviewModeForPage(currentPage);
            var panel = new AvatarPreviewPanel(pane, mode, CreatePreviewStrings(),
                PreviewCoreConfig, "ado-optimization-preview-host");
            panel.CameraViews.AddToClassList("ado-optimization-preview-views");
            panel.ResetViewButton.AddToClassList("ado-optimization-preview-reset");
            // Avatar Transmute hides excluded objects on the covered-face preview only; every other
            // page shows them so the analysis and the picture stay identical to AT.
            if (mode == AvatarPreviewMode.CoveredFaces) panel.View.ConfigureCopy = HideExcludedObjects;
            if (mode == AvatarPreviewMode.Bones)
            {
                panel.View.SetBoneView(bonePreviewView);
                panel.View.SetAlwaysKeptBonesVisible(showAlwaysKeptBones);
                panel.View.BoneDisplayChanged += () =>
                {
                    bonePreviewView = panel.View.BoneView;
                    showAlwaysKeptBones = panel.View.ShowAlwaysKeptBones;
                };
            }
            previewPanel = panel;

            layout.Add(settings);
            layout.Add(pane);
            content.Add(layout);
            buildSettings(settings);
            if (currentPage == AdoPage.Bones) BuildBonePreviewCard(settings, panel);

            // The optimisation page owns the whole content viewport: the settings column and the
            // preview card stretch to the page (flex chain in AdoWindow.uss) and only the settings
            // column scrolls. The outer page scroll is released for optimisation pages by pinning
            // the scroll content to the viewport height; its geometry event tracks live resizes.
            // Stacked windows release the height so the page scrolls as a whole like other pages.
            var pageContent = shell.MainContent.contentContainer;
            var viewport = shell.MainContent.contentViewport;
            bool stacked = false;

            void FillViewport()
            {
                if (stacked) return;
                float height = viewport.resolvedStyle.height;
                if (float.IsNaN(height) || float.IsInfinity(height) || height <= 0f) return;
                pageContent.style.height = new Length(height, LengthUnit.Pixel);
            }

            void ApplyLayout(float width)
            {
                bool wasStacked = stacked;
                stacked = width < 820f;
                content.EnableInClassList("ado-page--stacked", stacked);
                layout.style.flexDirection = stacked ? FlexDirection.Column : FlexDirection.Row;
                settings.style.width = Length.Percent(stacked ? 100f : 48f);
                settings.style.flexGrow = 0f;
                pane.style.marginLeft = new Length(stacked ? 0f : 14f, LengthUnit.Pixel);
                pane.style.flexGrow = stacked ? 0f : 1f;
                if (stacked)
                {
                    settings.style.height = StyleKeyword.Auto;
                    pane.style.width = Length.Percent(100f);
                    pane.style.height = new Length(540f, LengthUnit.Pixel);
                    panel.Host.style.minHeight = 320f;
                    pageContent.style.height = StyleKeyword.Null;
                }
                else
                {
                    settings.style.height = StyleKeyword.Auto;
                    pane.style.width = StyleKeyword.Auto;
                    pane.style.height = StyleKeyword.Auto;
                    panel.Host.style.minHeight = new Length(280f, LengthUnit.Pixel);
                    if (wasStacked) shell.MainContent.scrollOffset = Vector2.zero;
                    FillViewport();
                }
            }

            pageContent.AddToClassList("ado-content--fill");
            layout.RegisterCallback<GeometryChangedEvent>(evt => ApplyLayout(evt.newRect.width));
            viewport.RegisterCallback<GeometryChangedEvent>(_ => FillViewport());

            panel.View.SetAvatar(targetAvatar);
            if (currentPage == AdoPage.Polygons)
            {
                polygonPreview = new AdoPolygonPreview(targetAvatar, profile, panel.View);
                polygonPreview.RequestRefresh(debounce: false);
            }
        }

        private static AvatarPreviewMode PreviewModeForPage(AdoPage page) => page switch
        {
            AdoPage.CoveredFaces => AvatarPreviewMode.CoveredFaces,
            AdoPage.Bones => AvatarPreviewMode.Bones,
            _ => AvatarPreviewMode.Original
        };

        private AvatarPreviewStrings CreatePreviewStrings() => new AvatarPreviewStrings
        {
            Title = T("preview_title"),
            Loading = T("preview_loading"),
            Controls = T("preview_controls"),
            ChooseAvatar = T("preview_choose_avatar"),
            Unavailable = T("preview_unavailable"),
            ResetView = T("preview_reset"),
            Front = T("preview_front"),
            Side = T("preview_side"),
            Back = T("preview_back"),
            Wireframe = T("preview_wireframe"),
            ShowGarments = T("preview_show_garments"),
            ShowProtected = T("preview_show_protected"),
            LegendKept = T("preview_bone_kept"),
            LegendMerge = T("preview_bone_merge"),
            LegendProtected = T("preview_bone_protected"),
            BoneBefore = T("preview_bone_before"),
            BoneAfter = T("preview_bone_after"),
            ShowAlwaysKeptBones = T("preview_bone_show_always"),
            CoverDisabled = T("preview_cover_disabled"),
            Analyzing = T("preview_analyzing"),
            AnalysisStopped = T("preview_analysis_stopped"),
            AnalysisFailed = T("preview_analysis_failed"),
            BoneFailed = T("preview_bone_failed"),
            BoneHint = T("preview_bone_hint"),
            BoneUnknown = T("preview_bone_unknown"),
            BonePreviewTitle = T("preview_bone_title"),
            BonePreviewEmpty = T("preview_bone_empty"),
            BonePreviewStale = T("preview_bone_stale"),
            UpdatePreview = T("preview_update"),
            ClearPreview = T("preview_clear"),
            FaceCounts = (removed, protectedFaces) =>
                AdoLocalizer.Format("preview_face_counts", removed, protectedFaces),
            BoneCounts = (skinBones, estimatedBones) =>
                AdoLocalizer.Format("preview_bone_counts", skinBones, estimatedBones),
            BoneAfterCounts = estimatedBones =>
                AdoLocalizer.Format("preview_bone_after_counts", estimatedBones),
            BoneFoldedReason = (bone, folded) =>
                AdoLocalizer.Format("preview_bone_folded", bone, folded),
            BonePlanCounts = (safeCandidates, plannedMerges) =>
                AdoLocalizer.Format("preview_bone_plan_counts", safeCandidates, plannedMerges),
            BoneMergeReason = (bone, target) =>
                AdoLocalizer.Format("preview_bone_merge_reason", bone, target),
            BoneProtectedReason = bone => AdoLocalizer.Format("preview_bone_protected_reason", bone),
            BoneKeptReason = bone => AdoLocalizer.Format("preview_bone_kept_reason", bone)
        };

        private OptimizationConfig PreviewCoreConfig()
        {
            var config = ToConfig();
            if (config != null && profile?.excludedObjectIds != null)
                config.excludedObjectIds = new List<string>(profile.excludedObjectIds);
            return config;
        }

        private void HideExcludedObjects(GameObject copy)
        {
            if (!copy || profile?.excludedObjectIds == null) return;
            foreach (var id in profile.excludedObjectIds)
            {
                var excluded = HierarchyId.Resolve(copy.transform, id);
                if (excluded && excluded != copy.transform) excluded.gameObject.SetActive(false);
            }
        }

        private void BuildBonePreviewCard(VisualElement parent, AvatarPreviewPanel panel)
        {
            var card = new ShikiCard(T("preview_bone_title")) { name = "ado-bone-preview-result" };
            card.AddToClassList("ado-bone-preview-result");
            var update = new ShikiButton(T("preview_update"), ShikiButtonVariant.Ghost, onClick: () =>
            {
                if (!panel.View.RequestBonePreviewNow()) panel.View.SettingsChanged();
                RefreshBonePreviewCard(card, panel);
            }) { name = "ado-bone-preview-update" };
            card.HeaderActions.Add(update);
            var clear = new ShikiButton(T("preview_clear"), ShikiButtonVariant.Ghost, onClick: () =>
            {
                panel.View.ClearBonePreview();
                RefreshBonePreviewCard(card, panel);
            }) { name = "ado-bone-preview-clear" };
            card.HeaderActions.Add(clear);
            parent.Add(card);
            panel.View.BonePlanChanged += () => RefreshBonePreviewCard(card, panel);
            RefreshBonePreviewCard(card, panel);
        }

        private void RefreshBonePreviewCard(ShikiCard card, AvatarPreviewPanel panel)
        {
            if (card == null || panel == null) return;
            var body = card.Body;
            body.Clear();
            var summary = panel.View.BoneSummary;
            card.HeaderActions.Q<ShikiButton>("ado-bone-preview-update")
                ?.SetEnabled(targetAvatar != null);
            card.HeaderActions.Q<ShikiButton>("ado-bone-preview-clear")
                ?.SetEnabled(summary != null);
            if (summary == null)
            {
                body.Add(PreviewDescriptionLabel(T("preview_bone_empty"), "ado-bone-preview-empty"));
                return;
            }
            if (panel.View.IsBoneSummaryStale)
                body.Add(PreviewDescriptionLabel(T("preview_bone_stale")));
            body.Add(PreviewDescriptionLabel(AdoLocalizer.Format("preview_bone_counts",
                summary.SkinBones, summary.EstimatedBones)));
            body.Add(PreviewDescriptionLabel(AdoLocalizer.Format("preview_bone_plan_counts",
                summary.SafeCandidates, summary.PlannedMerges)));
            foreach (var merge in summary.Merges)
                body.Add(PreviewDescriptionLabel("• " + merge));
            foreach (var note in summary.Notes)
                body.Add(PreviewDescriptionLabel(note));
        }

        private static Label PreviewDescriptionLabel(string text, string name = null)
        {
            var label = new Label(text);
            if (!string.IsNullOrEmpty(name)) label.name = name;
            label.AddToClassList("ado-description");
            label.style.whiteSpace = WhiteSpace.Normal;
            return label;
        }

        private void BuildPolygonsSettings(VisualElement parent)
        {
            Heading(parent, T("page_polygons"), T("desc_polygons"));
            var card = Surface();
            parent.Add(card);

            bool decimate = profile.reducePolygons && profile.decimatePolygons;
            bool performance = decimate && profile.decimatePerformancePriority;
            bool appearance = profile.reducePolygons && profile.appearanceAwareReduction && !profile.decimatePolygons;
            bool enabled = decimate || appearance;
            int mode = !enabled ? 0 : appearance ? 1 : performance ? 3 : 2;
            bool ratioMode = mode == 2 && !profile.decimateAutoAdjust;
            var method = new ShikiSegmented(new[]
            {
                T("polygons_none"), T("polygons_appearance"), T("polygons_standard"), T("polygons_performance")
            }, mode) { name = "ado-polygons-method" };
            method.RegisterValueChangedCallback(evt =>
            {
                profile.reducePolygons = evt.newValue != 0;
                profile.appearanceAwareReduction = evt.newValue == 1;
                profile.decimatePolygons = evt.newValue >= 2;
                profile.decimatePerformancePriority = evt.newValue == 3;
                if (evt.newValue >= 2) profile.decimateAutoAdjust = true;
                CommitProfile();
                BuildUi();
            });
            AddRow(card.Body, "polygons_method", method, "polygons_method_desc");
            if (mode == 3)
                card.Body.Add(PreviewDescriptionLabel(T("polygons_performance_desc")));

            long totalTriangles = TotalVisibleTriangles(targetAvatar);
            int targetUpperBound = TargetUpperBound(totalTriangles);
            int targetValue = decimate ? profile.decimateTargetTriangles : profile.targetTriangles;
            var target = TargetTriangleControl(targetValue, 1, targetUpperBound, value =>
            {
                ApplyOverallTarget(profile, decimate, value, totalTriangles);
                CommitProfile();
            }, "ado-polygons-target");
            target.SetEnabled(enabled && !ratioMode);
            string targetDescription = mode == 1 ? "polygons_target_appearance_desc"
                : mode == 3 ? "polygons_target_performance_desc"
                : ratioMode ? "polygons_ratio_toggle_desc"
                : "polygons_target_desc";
            AddRow(card.Body, "polygons_target", target, targetDescription);

            if (mode >= 2 && !ratioMode)
                card.Body.Add(PreviewDescriptionLabel(T("polygons_auto_note")));

            AddSwitchRow(card.Body, "polygons_seams", "polygons_seams_desc", profile.decimatePreserveSeams,
                value => { profile.decimatePreserveSeams = value; CommitProfile(); });

            AddRow(card.Body, "qem_quality", OptimizationCommonPanels.Select(
                new[] { T("qem_fast"), T("qem_balanced"), T("qem_high") },
                Mathf.Clamp(profile.decimationQualityMode, 0, 2),
                value => { profile.decimationQualityMode = value; CommitProfile(); }), "qem_quality_desc");

            var advanced = new ShikiCard(T("polygons_advanced"), T("polygons_advanced_desc"));
            advanced.AddToClassList("ado-surface");
            parent.Add(advanced);

            var ratioToggle = OptimizationCommonPanels.Switch(ratioMode, value =>
            {
                profile.decimateAutoAdjust = !value;
                CommitProfile();
                BuildUi();
            });
            ratioToggle.name = "ado-polygons-ratio-toggle";
            ratioToggle.SetEnabled(mode == 2);
            AddRow(advanced.Body, "polygons_ratio_toggle", ratioToggle, "polygons_ratio_toggle_desc");

            var ratio = OptimizationCommonPanels.PercentControl(profile.decimateRatio, value =>
            {
                profile.decimateRatio = value;
                CommitProfile();
            }, minimum: 0.05f);
            ratio.name = "ado-polygons-ratio";
            ratio.SetEnabled(mode == 2 && ratioMode);
            AddRow(advanced.Body, "polygons_ratio", ratio, "polygons_ratio_desc");

            BuildCommonCleanup(parent);
        }

        private void BuildCommonCleanup(VisualElement parent)
        {
            var cleanup = new ShikiCard(T("cleanup_title"), T("cleanup_desc"));
            cleanup.AddToClassList("ado-surface");
            parent.Add(cleanup);

            AddSwitchRow(cleanup.Body, "reduce_hidden_objects", "reduce_hidden_objects_desc",
                profile.removeHiddenObjects,
                value => { profile.removeHiddenObjects = value; CommitProfile(); });
            AddSwitchRow(cleanup.Body, "reduce_compact", null, profile.compactMeshes,
                value => { profile.compactMeshes = value; CommitProfile(); });
            AddSwitchRow(cleanup.Body, "reduce_blendshapes", "reduce_blendshapes_desc",
                profile.preserveBlendShapesDuringOptimization,
                value => { profile.preserveBlendShapesDuringOptimization = value; CommitProfile(); });
            AddSwitchRow(cleanup.Body, "reduce_trim_bones", "reduce_trim_bones_desc",
                profile.trimUnusedSkinBones,
                value => { profile.trimUnusedSkinBones = value; CommitProfile(); });

            var sizeOptions = new[] { 512, 1024, 2048, 4096 };
            if (Array.IndexOf(sizeOptions, profile.maxTextureSize) < 0)
                sizeOptions = sizeOptions.Append(profile.maxTextureSize).OrderBy(n => n).ToArray();
            var size = OptimizationCommonPanels.Select(sizeOptions.Select(n => n.ToString()).ToArray(),
                Mathf.Max(0, Array.IndexOf(sizeOptions, profile.maxTextureSize)), value =>
                {
                    profile.maxTextureSize = sizeOptions[value];
                    CommitProfile();
                });
            size.SetEnabled(profile.resizeTextures);
            AddSwitchRow(cleanup.Body, "reduce_resize_textures", null, profile.resizeTextures, value =>
            {
                profile.resizeTextures = value;
                size.SetEnabled(value);
                CommitProfile();
            });
            AddRow(cleanup.Body, "mat_texture_size", size);

            AddSwitchRow(cleanup.Body, "reduce_seams_cluster", null, profile.clusterPreserveSeams,
                value => { profile.clusterPreserveSeams = value; CommitProfile(); });
            AddRow(cleanup.Body, "reduce_folder", OptimizationCommonPanels.PathField(
                profile.outputFolder, "Assets/ADO_Generated", value =>
                {
                    profile.outputFolder = value;
                    CommitProfile();
                }), "reduce_folder_desc");
            AddSwitchRow(cleanup.Body, "conservative_protection", "conservative_protection_desc",
                profile.conservativeReferenceProtection, value =>
                {
                    profile.conservativeReferenceProtection = value;
                    CommitProfile();
                });
        }

        private void BuildCoveredFacesSettings(VisualElement parent)
        {
            Heading(parent, T("page_coveredfaces"), T("desc_coveredfaces"));
            var card = Surface();
            parent.Add(card);

            AddSwitchRow(card.Body, "covered_enable", null, profile.removeCoveredFaces,
                value => { profile.removeCoveredFaces = value; CommitProfile(); BuildUi(); });

            if (!profile.removeCoveredFaces)
            {
                card.Body.Add(PreviewDescriptionLabel(T("covered_off_note")));
                return;
            }

            var distance = OptimizationCommonPanels.FloatControl(profile.coverMaxDistance,
                0.001f, 0.1f, 0.001f, value =>
                {
                    profile.coverMaxDistance = value;
                    CommitProfile();
                }, value => F("covered_distance_value", value));
            AddRow(card.Body, "covered_distance", distance, "covered_distance_desc");

            AddRow(card.Body, "covered_rings", OptimizationCommonPanels.IntControl(
                profile.coverBoundaryRings, 0, 3, 1,
                value => { profile.coverBoundaryRings = value; CommitProfile(); }), "covered_rings_desc");

            AddSwitchRow(card.Body, "covered_morph", "covered_morph_desc", profile.coverProtectMorphVertices,
                value => { profile.coverProtectMorphVertices = value; CommitProfile(); });
            AddSwitchRow(card.Body, "covered_pose", "covered_pose_desc", profile.checkCoveredFacesInPoses,
                value => { profile.checkCoveredFacesInPoses = value; CommitProfile(); });
            card.Body.Add(new ShikiAlert(ShikiAlertVariant.Warning, T("covered_body_warning"), null));
        }

        private void BuildBonesSettings(VisualElement parent)
        {
            Heading(parent, T("page_bones"), T("desc_bones"));
            var card = Surface();
            parent.Add(card);

            var mode = new ShikiSelect(new[]
            {
                T("bone_keep"), T("bone_auto"), T("bone_reduce"), T("bone_selected")
            }, Mathf.Clamp(profile.boneMergeMode, 0, 3)) { name = "ado-bone-mode" };
            mode.RegisterValueChangedCallback(evt =>
            {
                profile.boneMergeMode = evt.newValue;
                CommitProfile();
                BuildUi();
            });
            AddRow(card.Body, "bones_mode", mode, "bones_mode_desc");

            if (profile.boneMergeMode == 0)
            {
                card.Body.Add(PreviewDescriptionLabel(T("bones_keep_hint")));
            }
            else
            {
                AddRow(card.Body, "bones_ratio",
                    OptimizationCommonPanels.PercentControl(profile.boneRemainingRatio, value =>
                    {
                        profile.boneRemainingRatio = value;
                        CommitProfile();
                    }, minimum: 0.1f), "bones_ratio_desc");
                if (profile.boneMergeMode == 1)
                {
                    AddRow(card.Body, "bones_weight", OptimizationCommonPanels.FloatControl(
                        profile.boneAutoMaxAverageWeight, 0.01f, 0.3f, 0.01f, value =>
                        {
                            profile.boneAutoMaxAverageWeight = value;
                            CommitProfile();
                        }, value => value.ToString("0.###",
                            System.Globalization.CultureInfo.InvariantCulture)), "bones_weight_desc");
                }
            }

            if (profile.boneMergeMode == 3) BuildSelectedBonesCard(parent);

            var targets = new ShikiCard(T("bones_targets"));
            targets.AddToClassList("ado-surface");
            AddSwitchRow(targets.Body, "bones_outfit", "bones_outfit_desc", profile.autoBoneMergeOutfitOnly,
                value => { profile.autoBoneMergeOutfitOnly = value; CommitProfile(); BuildUi(); });
            if (!profile.autoBoneMergeOutfitOnly)
                targets.Body.Add(new ShikiAlert(ShikiAlertVariant.Warning, T("bones_outfit_warning"), null));
            AddSwitchRow(targets.Body, "bones_unsafe", "bones_unsafe_desc", profile.allowUnsafeBodyBoneMerge,
                value => { profile.allowUnsafeBodyBoneMerge = value; CommitProfile(); BuildUi(); });
            if (profile.allowUnsafeBodyBoneMerge)
                targets.Body.Add(new ShikiAlert(ShikiAlertVariant.Danger, T("bones_unsafe_warning"), null));
            parent.Add(targets);

            var safety = new ShikiCard(T("bones_safety"));
            safety.AddToClassList("ado-surface");
            safety.Body.Add(new ShikiFormRow(T("bones_protect_humanoid"),
                T("bones_protect_humanoid_note"), null, null));
            AddSwitchRow(safety.Body, "bones_protect_physics", null, profile.preservePhysicsBones,
                value => { profile.preservePhysicsBones = value; CommitProfile(); });
            AddSwitchRow(safety.Body, "bones_protect_constraints", null, profile.preserveConstraintBones,
                value => { profile.preserveConstraintBones = value; CommitProfile(); });
            AddSwitchRow(safety.Body, "bones_protect_animated", null, profile.preserveAnimatedBones,
                value => { profile.preserveAnimatedBones = value; CommitProfile(); });
            AddSwitchRow(safety.Body, "bones_protect_branches", null, profile.preserveBranchingBones,
                value => { profile.preserveBranchingBones = value; CommitProfile(); });
            AddSwitchRow(safety.Body, "bones_remove_transforms", "bones_remove_transforms_desc",
                profile.removeMergedBoneTransforms,
                value => { profile.removeMergedBoneTransforms = value; CommitProfile(); });
            parent.Add(safety);
        }

        private void BuildSelectedBonesCard(VisualElement parent)
        {
            var card = new ShikiCard(T("bones_selected"), T("bones_selected_desc"));
            card.AddToClassList("ado-surface");
            var add = new ShikiButton(T("bones_add_selected"), ShikiButtonVariant.Secondary,
                onClick: AddSelectedBonesToMerge) { name = "ado-bones-add-selected" };
            add.SetEnabled(targetAvatar != null);
            card.Body.Add(add);

            profile.selectedBoneMergePaths ??= new List<string>();
            if (profile.selectedBoneMergePaths.Count == 0)
            {
                card.Body.Add(PreviewDescriptionLabel(T("bones_none_selected"), "ado-bones-empty"));
            }
            else
            {
                card.Body.Add(new ShikiButton(T("bones_clear_selected"), ShikiButtonVariant.Ghost,
                    onClick: () =>
                    {
                        profile.selectedBoneMergePaths.Clear();
                        CommitProfile();
                        BuildUi();
                    }));
                foreach (var path in profile.selectedBoneMergePaths.ToArray())
                {
                    var line = new VisualElement();
                    line.style.flexDirection = FlexDirection.Row;
                    line.style.alignItems = Align.Center;
                    var label = new Label(path);
                    label.style.flexGrow = 1f;
                    label.style.whiteSpace = WhiteSpace.Normal;
                    line.Add(label);
                    var remove = new ShikiButton(T("bones_remove_path"), ShikiButtonVariant.Ghost,
                        onClick: () =>
                        {
                            profile.selectedBoneMergePaths.Remove(path);
                            CommitProfile();
                            BuildUi();
                        });
                    line.Add(remove);
                    card.Body.Add(line);
                }
            }
            parent.Add(card);
        }

        private void AddSelectedBonesToMerge()
        {
            if (!targetAvatar) return;
            profile.selectedBoneMergePaths ??= new List<string>();
            foreach (var selected in Selection.transforms)
            {
                if (!selected || selected == targetAvatar.transform) continue;
                string path = HierarchyId.Of(targetAvatar.transform, selected);
                if (string.IsNullOrEmpty(path) || profile.selectedBoneMergePaths.Contains(path)) continue;
                profile.selectedBoneMergePaths.Add(path);
            }
            CommitProfile();
            BuildUi();
        }

        private void BuildMeshesSettings(VisualElement parent)
        {
            Heading(parent, T("page_meshes"), T("desc_meshes"));
            var listing = Surface();
            parent.Add(listing);
            if (!targetAvatar)
            {
                listing.Body.Add(new Label(T("meshes_select_avatar")));
                return;
            }

            profile.meshRules ??= new List<AdoMeshRule>();
            profile.decimateDisabledRendererIds ??= new List<string>();
            profile.decimateLockedRendererIds ??= new List<string>();
            profile.decimateAutoManagedRendererIds ??= new List<string>();
            profile.decimateRendererIds ??= new List<string>();
            profile.excludedObjectIds ??= new List<string>();

            var toolbar = new VisualElement();
            toolbar.style.flexDirection = FlexDirection.Row;
            toolbar.style.alignItems = Align.Center;
            toolbar.style.marginBottom = 8f;
            var search = new ShikiSearchField(T("meshes_search"), T("meshes_search"))
            { name = "ado-mesh-search" };
            search.style.flexGrow = 1f;
            search.style.maxWidth = 320f;
            search.style.marginRight = 8f;
            var badges = new VisualElement();
            badges.style.flexDirection = FlexDirection.Row;
            badges.style.flexWrap = Wrap.Wrap;
            toolbar.Add(search);
            toolbar.Add(badges);
            listing.Body.Add(toolbar);

            var global = new Label(T("meshes_ratio_value") + " " + PercentText(profile.decimateRatio) +
                (profile.decimatePolygons
                    ? " · " + T("polygons_target") + " " +
                      profile.decimateTargetTriangles.ToString("N0")
                    : profile.reducePolygons && profile.appearanceAwareReduction
                        ? " · " + T("polygons_target") + " " + profile.targetTriangles.ToString("N0")
                        : string.Empty));
            global.AddToClassList("ado-description");
            global.style.whiteSpace = WhiteSpace.Normal;
            listing.Body.Add(global);

            listing.Body.Add(BuildMeshHeaderRow());
            var rows = new VisualElement();
            listing.Body.Add(rows);
            Label emptyLabel = null;
            string query = string.Empty;
            var entries = new List<(string Id, string Name, string Path, VisualElement Row,
                VisualElement Details)>();
            var expanded = new HashSet<string>(StringComparer.Ordinal);
            var cached = new List<(string Id, string Name, string Path, long Triangles)>();
            foreach (var renderer in targetAvatar.GetComponentsInChildren<Renderer>(true))
            {
                if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
                if (!mesh) continue;
                string id = HierarchyId.Of(targetAvatar.transform, renderer.transform);
                if (string.IsNullOrEmpty(id)) continue;
                cached.Add((id, renderer.name, HierarchyId.Label(targetAvatar.transform, renderer.transform),
                    CoreMeshUtility.CountTriangles(mesh)));
            }

            search.RegisterValueChangedCallback(evt =>
            {
                query = evt.newValue ?? string.Empty;
                ApplyFilter();
            });

            RenderRows();

            void ApplyFilter()
            {
                int visible = 0;
                foreach (var entry in entries)
                {
                    bool match = string.IsNullOrEmpty(query) ||
                                 entry.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 entry.Path.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    entry.Row.style.display = match ? DisplayStyle.Flex : DisplayStyle.None;
                    entry.Details.style.display = match && expanded.Contains(entry.Id)
                        ? DisplayStyle.Flex
                        : DisplayStyle.None;
                    if (match) visible++;
                }
                if (emptyLabel != null)
                    emptyLabel.style.display = visible == 0 ? DisplayStyle.Flex : DisplayStyle.None;
            }

            void Edit(Action<AdoProfileData> edit)
            {
                edit?.Invoke(profile);
                CommitProfile();
            }

            void EditRule(string id, Action<AdoMeshRule> edit) => Edit(_ =>
            {
                var rule = FindOrCreateMeshRule(id);
                if (rule != null) edit(rule);
            });

            void RenderRows()
            {
                rows.Clear();
                entries.Clear();
                badges.Clear();
                int ruleCount = profile.meshRules.Count(rule => rule != null);
                if (ruleCount > 0)
                    badges.Add(new ShikiBadge(F("meshes_rule_count", ruleCount)));
                if (profile.excludedObjectIds.Count > 0)
                    badges.Add(new ShikiBadge(F("meshes_hidden_count", profile.excludedObjectIds.Count),
                        ShikiBadgeVariant.Danger));

                foreach (var item in cached)
                {
                    string id = item.Id;
                    long triangles = item.Triangles;
                    var rule = FindMeshRule(id);

                    var meshCell = new VisualElement();
                    meshCell.style.flexDirection = FlexDirection.Column;
                    var nameLabel = new Label(item.Name) { displayTooltipWhenElided = true };
                    nameLabel.tooltip = item.Path;
                    meshCell.Add(nameLabel);
                    var trisLabel = new Label(F("meshes_triangles", triangles));
                    trisLabel.AddToClassList("ado-description");
                    meshCell.Add(trisLabel);

                    var protection = new ShikiSelect(new[]
                    {
                        T("meshes_protect_inherit"), T("meshes_protect_auto"),
                        T("meshes_protect_keep"), T("meshes_protect_reduce")
                    }, ProtectionIndex(rule)) { name = "ado-mesh-protect-" + id };
                    protection.style.width = Length.Percent(100f);
                    SetSelectTooltip(protection);
                    protection.RegisterValueChangedCallback(evt =>
                    {
                        EditRule(id, current =>
                        {
                            current.useCustomProtection = evt.newValue != 0;
                            if (evt.newValue != 0)
                                current.protection = Mathf.Clamp(evt.newValue - 1, 0, 2);
                        });
                        SetSelectTooltip(protection);
                    });

                    var occlusion = new ShikiSelect(new[]
                    {
                        T("meshes_role_auto"), T("meshes_role_inner"),
                        T("meshes_role_cover"), T("meshes_role_exclude")
                    }, rule != null ? Mathf.Clamp(rule.occlusionRole, 0, 3) : 0)
                    { name = "ado-mesh-role-" + id };
                    occlusion.style.width = Length.Percent(100f);
                    SetSelectTooltip(occlusion);
                    occlusion.RegisterValueChangedCallback(evt =>
                    {
                        EditRule(id, current => current.occlusionRole = evt.newValue);
                        SetSelectTooltip(occlusion);
                    });

                    var status = new VisualElement();
                    status.style.flexDirection = FlexDirection.Row;
                    status.style.flexWrap = Wrap.Wrap;
                    var ratioButton = new ShikiButton(string.Empty, ShikiButtonVariant.Ghost)
                    { name = "ado-mesh-ratio-" + id };
                    var targetCell = new VisualElement();
                    targetCell.style.flexDirection = FlexDirection.Column;
                    targetCell.style.alignItems = Align.FlexStart;
                    targetCell.Add(ratioButton);
                    targetCell.Add(status);

                    var targetRow = new VisualElement();
                    targetRow.style.flexDirection = FlexDirection.Row;
                    targetRow.style.flexWrap = Wrap.Wrap;
                    targetRow.style.alignItems = Align.Center;
                    targetRow.style.paddingLeft = 16f;
                    targetRow.style.paddingRight = 16f;
                    targetRow.style.paddingBottom = 6f;
                    var modeChoices = new[] { T("meshes_ratio_mode"), T("meshes_target_mode") };
                    var targetModeSelect = new ShikiSelect(modeChoices,
                        rule != null && rule.useTargetTriangles ? 1 : 0)
                    { name = "ado-mesh-mode-" + id };
                    targetModeSelect.style.minWidth = 128f;
                    targetModeSelect.style.marginRight = 8f;
                    targetModeSelect.tooltip = T("meshes_ratio_mode") + " / " + T("meshes_target_mode");
                    targetRow.Add(targetModeSelect);
                    var ratioLabel = new Label(T("meshes_ratio_value")) { name = "ado-mesh-ratio-label-" + id };
                    ratioLabel.style.minWidth = 84f;
                    ratioLabel.style.marginRight = 8f;
                    targetRow.Add(ratioLabel);
                    var targetValue = new Label(string.Empty);
                    targetValue.style.minWidth = 140f;
                    targetValue.style.unityTextAlign = TextAnchor.MiddleRight;
                    VisualElement ratioHost = null;
                    IntegerField targetField = null;
                    ShikiButton reset = null;
                    ratioHost = OptimizationCommonPanels.PercentControl(
                        ResolveMeshRatio(profile, rule, triangles), value =>
                        {
                            EditRule(id, current =>
                            {
                                current.useCustomDecimateRatio = true;
                                current.useTargetTriangles = false;
                                current.decimateRatio = value;
                            });
                            Edit(data =>
                            {
                                data.decimateAutoManagedRendererIds.Remove(id);
                                if (!data.decimateLockedRendererIds.Contains(id))
                                    data.decimateLockedRendererIds.Add(id);
                            });
                            RefreshRatioControls();
                        });
                    ratioHost.style.flexGrow = 1f;
                    ratioHost.style.minWidth = 140f;
                    ratioHost.style.marginRight = 8f;
                    targetRow.Add(ratioHost);
                    targetField = new IntegerField
                    {
                        name = "ado-mesh-target-count-" + id,
                        isDelayed = true,
                        value = ResolveMeshTarget(profile, rule, triangles)
                    };
                    targetField.style.flexGrow = 1f;
                    targetField.style.minWidth = 140f;
                    targetField.style.marginRight = 8f;
                    targetField.tooltip = T("meshes_target_mode");
                    targetRow.Add(targetField);
                    targetRow.Add(targetValue);
                    targetModeSelect.RegisterValueChangedCallback(evt =>
                    {
                        var current = FindMeshRule(id);
                        if (evt.newValue == 1)
                        {
                            int target = current != null && current.useTargetTriangles
                                ? current.targetTriangles
                                : ResolveMeshTarget(profile, current, triangles);
                            Edit(data => SetMeshTarget(data, id, triangles, target));
                        }
                        else
                        {
                            Edit(data => SetMeshRatio(data, id,
                                ResolveMeshRatio(profile, current, triangles)));
                        }
                        RenderRows();
                    });
                    targetField.RegisterValueChangedCallback(evt =>
                    {
                        int next = ClampTargetTriangles(evt.newValue, triangles);
                        if (next != evt.newValue) targetField.SetValueWithoutNotify(next);
                        Edit(data => SetMeshTarget(data, id, triangles, next));
                        RefreshRatioControls();
                    });
                    reset = new ShikiButton(T("meshes_override_reset"), ShikiButtonVariant.Ghost,
                        onClick: () =>
                        {
                            Edit(data => ResetMeshRatio(data, id));
                            RenderRows();
                        }) { name = "ado-mesh-reset-" + id };
                    reset.style.marginLeft = 8f;
                    targetRow.Add(reset);

                    var details = new VisualElement();
                    details.style.flexDirection = FlexDirection.Column;
                    details.style.paddingLeft = 16f;
                    details.style.paddingRight = 16f;
                    details.style.paddingBottom = 8f;

                    var include = OptimizationCommonPanels.Switch(IsMeshIncluded(profile, id), value =>
                        Edit(data => SetMeshIncluded(data, id, value)));
                    AddRow(details, "meshes_include", include, "meshes_include_desc");

                    var overrideToggle = OptimizationCommonPanels.Switch(HasMeshOverride(rule), value =>
                    {
                        if (value)
                        {
                            EditRule(id, current =>
                            {
                                current.useCustomDecimateRatio = true;
                                current.useTargetTriangles = false;
                                current.decimateRatio = ResolveMeshRatio(profile, current, triangles);
                            });
                        }
                        else
                        {
                            Edit(data => ResetMeshRatio(data, id));
                        }
                        RenderRows();
                    });
                    AddRow(details, "meshes_override_ratio", overrideToggle);

                    var hideCopy = OptimizationCommonPanels.Switch(
                        profile.excludedObjectIds.Contains(id), value =>
                        {
                            Edit(data => SetMeshHidden(data, id, value));
                            RenderRows();
                        });
                    AddRow(details, "meshes_hide_copy", hideCopy, "meshes_hide_copy_desc");

                    var tightFit = OptimizationCommonPanels.Switch(rule?.coverTightFit == true,
                        value => EditRule(id, current => current.coverTightFit = value));
                    AddRow(details, "meshes_tight", tightFit, "meshes_tight_desc");

                    var morphPose = OptimizationCommonPanels.Switch(rule?.coverUseCurrentMorphPose == true,
                        value => EditRule(id, current => current.coverUseCurrentMorphPose = value));
                    AddRow(details, "meshes_morph_pose", morphPose, "meshes_morph_pose_desc");

                    var removeInside = OptimizationCommonPanels.Switch(rule?.removeInsideBox == true,
                        value => EditRule(id, current => current.removeInsideBox = value));
                    AddRow(details, "meshes_remove_inside_box", removeInside,
                        "meshes_remove_inside_box_desc");

                    var boxes = rule?.removalBoxes;
                    if (boxes != null)
                    {
                        for (int boxIndex = 0; boxIndex < boxes.Count; boxIndex++)
                        {
                            int capturedIndex = boxIndex;
                            var box = boxes[capturedIndex];
                            if (box == null) continue;
                            var boxCard = new ShikiCard(string.IsNullOrWhiteSpace(box.name)
                                ? T("meshes_box")
                                : box.name);
                            boxCard.AddToClassList("ado-surface");
                            AddRow(boxCard.Body, "meshes_box_enabled", OptimizationCommonPanels.Switch(
                                box.enabled, value => EditRule(id,
                                    current => current.removalBoxes[capturedIndex].enabled = value)));
                            var center = new Vector3Field(T("meshes_box_center")) { value = box.bounds.center };
                            center.RegisterValueChangedCallback(evt => EditRule(id,
                                current => current.removalBoxes[capturedIndex].bounds.center = evt.newValue));
                            boxCard.Body.Add(center);
                            var size = new Vector3Field(T("meshes_box_size")) { value = box.bounds.size };
                            size.RegisterValueChangedCallback(evt => EditRule(id, current =>
                            {
                                var bounds = current.removalBoxes[capturedIndex].bounds;
                                bounds.size = new Vector3(Mathf.Max(0.001f, evt.newValue.x),
                                    Mathf.Max(0.001f, evt.newValue.y),
                                    Mathf.Max(0.001f, evt.newValue.z));
                                current.removalBoxes[capturedIndex].bounds = bounds;
                            }));
                            boxCard.Body.Add(size);
                            boxCard.Body.Add(new ShikiButton(T("meshes_box_remove"),
                                ShikiButtonVariant.Ghost, onClick: () =>
                                {
                                    EditRule(id, current => current.removalBoxes.RemoveAt(capturedIndex));
                                    RenderRows();
                                }));
                            details.Add(boxCard);
                        }
                    }
                    details.Add(new ShikiButton(T("meshes_box_add"), ShikiButtonVariant.Ghost,
                        onClick: () =>
                        {
                            EditRule(id, current =>
                            {
                                current.removalBoxes ??= new List<AdoRemovalBoxRule>();
                                current.removalBoxes.Add(new AdoRemovalBoxRule());
                            });
                            RenderRows();
                        }));
                    details.Add(new ShikiButton(T("meshes_rule_remove"), ShikiButtonVariant.Ghost,
                        onClick: () =>
                        {
                            var current = FindMeshRule(id);
                            if (current == null) return;
                            Edit(data => data.meshRules.Remove(current));
                            RenderRows();
                        }));

                    ratioButton.clicked += () =>
                    {
                        if (!expanded.Add(id)) expanded.Remove(id);
                        details.style.display = expanded.Contains(id)
                            ? DisplayStyle.Flex
                            : DisplayStyle.None;
                    };

                    RefreshRatioControls();
                    details.style.display = expanded.Contains(id) ? DisplayStyle.Flex : DisplayStyle.None;

                    var rowGroup = new VisualElement();
                    rowGroup.style.flexDirection = FlexDirection.Column;
                    rowGroup.Add(BuildMeshRow(meshCell, protection, occlusion, targetCell));
                    rowGroup.Add(targetRow);
                    rowGroup.Add(details);
                    rows.Add(rowGroup);
                    entries.Add((id, item.Name, item.Path, rowGroup, details));

                    void RefreshRatioControls()
                    {
                        if (ratioHost == null || targetField == null || reset == null) return;
                        var current = FindMeshRule(id);
                        bool hasOverride = HasMeshOverride(current);
                        bool targetMode = current != null && current.useTargetTriangles;
                        reset.style.display = hasOverride ? DisplayStyle.Flex : DisplayStyle.None;
                        targetModeSelect.SetValueWithoutNotify(targetMode ? 1 : 0);
                        ratioLabel.style.display = targetMode ? DisplayStyle.None : DisplayStyle.Flex;
                        ratioHost.style.display = targetMode ? DisplayStyle.None : DisplayStyle.Flex;
                        targetField.style.display = targetMode ? DisplayStyle.Flex : DisplayStyle.None;
                        targetField.SetValueWithoutNotify(ResolveMeshTarget(profile, current, triangles));
                        ratioButton.text = RatioStateText(profile, current, triangles);
                        targetValue.text = F("meshes_triangles",
                            ResolveMeshTarget(profile, current, triangles)) + " · " +
                            PercentText(ResolveMeshRatio(profile, current, triangles));
                        status.Clear();
                        if (profile.excludedObjectIds.Contains(id))
                            status.Add(new ShikiBadge(T("meshes_badge_hidden"), ShikiBadgeVariant.Danger));
                        if (current != null && current.useCustomProtection && current.protection == 1)
                            status.Add(new ShikiBadge(T("meshes_protect_keep"), ShikiBadgeVariant.Success));
                    }
                }

                emptyLabel = new Label(T("meshes_no_matches"));
                emptyLabel.AddToClassList("ado-description");
                rows.Add(emptyLabel);
                ApplyFilter();
            }
        }

        private static VisualElement BuildMeshHeaderRow()
        {
            var header = new VisualElement();
            header.style.flexDirection = FlexDirection.Row;
            header.style.alignItems = Align.Center;
            header.style.paddingBottom = 4f;
            header.Add(MeshCell("meshes_column_mesh", 30f));
            header.Add(MeshCell("meshes_column_protect", 20f));
            header.Add(MeshCell("meshes_column_hide", 20f));
            header.Add(MeshCell("meshes_column_ratio", 30f));
            return header;
        }

        private static VisualElement BuildMeshRow(VisualElement mesh, VisualElement protection,
            VisualElement occlusion, VisualElement target)
        {
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.alignItems = Align.Center;
            row.style.paddingTop = 4f;
            row.style.paddingBottom = 4f;
            float[] grow = { 30f, 20f, 20f, 30f };
            var cells = new[] { mesh, protection, occlusion, target };
            for (int i = 0; i < cells.Length; i++)
            {
                cells[i].style.flexGrow = grow[i];
                cells[i].style.minWidth = 0f;
                cells[i].style.marginRight = 8f;
                row.Add(cells[i]);
            }
            return row;
        }

        private static Label MeshCell(string key, float grow)
        {
            var label = new Label(T(key));
            label.style.flexGrow = grow;
            label.style.minWidth = 0f;
            label.style.marginRight = 8f;
            return label;
        }

        private static void SetSelectTooltip(ShikiSelect select)
        {
            if (select == null) return;
            int index = Mathf.Clamp(select.value, 0, select.Choices.Count - 1);
            select.tooltip = select.Choices.Count > 0 ? select.Choices[index] : string.Empty;
        }

        private AdoMeshRule FindMeshRule(string id) => FindMeshRule(profile, id);

        private static AdoMeshRule FindMeshRule(AdoProfileData data, string id) =>
            data?.meshRules?.Find(rule => rule != null && rule.rendererId == id);

        private AdoMeshRule FindOrCreateMeshRule(string id)
        {
            var rule = FindMeshRule(id);
            if (rule != null) return rule;
            profile.meshRules ??= new List<AdoMeshRule>();
            rule = new AdoMeshRule { rendererId = id, decimateRatio = profile.decimateRatio };
            profile.meshRules.Add(rule);
            return rule;
        }

        private static bool IsMeshIncluded(AdoProfileData data, string id) =>
            data.decimateSelectedOnly
                ? data.decimateRendererIds?.Contains(id) == true
                : data.decimateDisabledRendererIds?.Contains(id) != true;

        private static void SetMeshIncluded(AdoProfileData data, string id, bool include)
        {
            data.decimateRendererIds ??= new List<string>();
            data.decimateDisabledRendererIds ??= new List<string>();
            if (data.decimateSelectedOnly)
            {
                data.decimateDisabledRendererIds.Remove(id);
                if (include)
                {
                    if (!data.decimateRendererIds.Contains(id)) data.decimateRendererIds.Add(id);
                }
                else data.decimateRendererIds.Remove(id);
            }
            else if (include) data.decimateDisabledRendererIds.Remove(id);
            else if (!data.decimateDisabledRendererIds.Contains(id))
                data.decimateDisabledRendererIds.Add(id);
        }

        private static void SetMeshHidden(AdoProfileData data, string id, bool hidden)
        {
            data.excludedObjectIds ??= new List<string>();
            if (hidden)
            {
                if (!data.excludedObjectIds.Contains(id)) data.excludedObjectIds.Add(id);
            }
            else data.excludedObjectIds.Remove(id);
        }

        private static void ResetMeshRatio(AdoProfileData data, string id)
        {
            var rule = FindMeshRule(data, id);
            if (rule != null)
            {
                rule.useCustomDecimateRatio = false;
                rule.useTargetTriangles = false;
                rule.decimateRatio = data.decimateRatio;
            }
            data.decimateAutoManagedRendererIds?.Remove(id);
            data.decimateLockedRendererIds?.Remove(id);
        }

        private static bool HasMeshOverride(AdoMeshRule rule) =>
            rule != null && (rule.useCustomDecimateRatio || rule.useTargetTriangles);

        private static int ProtectionIndex(AdoMeshRule rule) =>
            rule != null && rule.useCustomProtection
                ? Mathf.Clamp(rule.protection + 1, 1, 3)
                : 0;

        private static float ResolveMeshRatio(AdoProfileData data, AdoMeshRule rule, long triangles)
        {
            if (rule != null && rule.useTargetTriangles && triangles > 0)
                return Mathf.Clamp((float)Math.Min(triangles, Math.Max(1, rule.targetTriangles)) /
                                   triangles, 0.01f, 1f);
            if (rule != null && rule.useCustomDecimateRatio)
                return Mathf.Clamp(rule.decimateRatio, 0.01f, 1f);
            return Mathf.Clamp(data?.decimateRatio ?? 0.7f, 0.01f, 1f);
        }

        private static int ResolveMeshTarget(AdoProfileData data, AdoMeshRule rule, long triangles)
        {
            if (triangles <= 0) return 0;
            if (rule != null && rule.useTargetTriangles)
                return (int)Math.Min(triangles, Math.Max(1L, rule.targetTriangles));
            long target = (long)Math.Ceiling(triangles * (double)ResolveMeshRatio(data, rule, triangles));
            return (int)Math.Min(int.MaxValue, Math.Max(1L, target));
        }

        private static string RatioStateText(AdoProfileData data, AdoMeshRule rule, long triangles) =>
            PercentText(ResolveMeshRatio(data, rule, triangles)) +
            (HasMeshOverride(rule) ? " · " + T("meshes_individual") : string.Empty);

        private static string PercentText(float ratio)
        {
            ratio = float.IsNaN(ratio) || float.IsInfinity(ratio) ? 0f : Mathf.Clamp01(ratio);
            return Mathf.RoundToInt(ratio * 100f).ToString() + "%";
        }

        internal static long TotalVisibleTriangles(GameObject avatar)
        {
            if (!avatar) return 0L;
            long total = 0L;
            foreach (var renderer in avatar.GetComponentsInChildren<Renderer>(true))
            {
                if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
                if (mesh) total += CoreMeshUtility.CountTriangles(mesh);
            }
            return total;
        }

        internal static int TargetUpperBound(long totalTriangles) =>
            totalTriangles > 0
                ? (int)Math.Min(int.MaxValue, totalTriangles)
                : 1000000;

        internal static int ClampTargetTriangles(int value, long totalTriangles) =>
            Mathf.Clamp(value, 1, TargetUpperBound(totalTriangles));

        internal static void ApplyOverallTarget(AdoProfileData data, bool decimate, int value,
            long totalTriangles)
        {
            if (data == null) return;
            int target = ClampTargetTriangles(value, totalTriangles);
            if (decimate) data.decimateTargetTriangles = target;
            else data.targetTriangles = target;
        }

        internal static void SetMeshTarget(AdoProfileData data, string id, long triangles, int target)
        {
            if (data == null || string.IsNullOrEmpty(id)) return;
            data.meshRules ??= new List<AdoMeshRule>();
            var rule = FindMeshRule(data, id);
            if (rule == null)
            {
                rule = new AdoMeshRule { rendererId = id, decimateRatio = data.decimateRatio };
                data.meshRules.Add(rule);
            }
            rule.useTargetTriangles = true;
            rule.targetTriangles = ClampTargetTriangles(target, triangles);
            rule.useCustomDecimateRatio = false;
            data.decimateAutoManagedRendererIds?.Remove(id);
            data.decimateLockedRendererIds?.Remove(id);
        }

        internal static void SetMeshRatio(AdoProfileData data, string id, float ratio)
        {
            if (data == null || string.IsNullOrEmpty(id)) return;
            data.meshRules ??= new List<AdoMeshRule>();
            var rule = FindMeshRule(data, id);
            if (rule == null)
            {
                rule = new AdoMeshRule { rendererId = id };
                data.meshRules.Add(rule);
            }
            rule.useCustomDecimateRatio = true;
            rule.decimateRatio = Mathf.Clamp(ratio, 0.01f, 1f);
            rule.useTargetTriangles = false;
            data.decimateAutoManagedRendererIds?.Remove(id);
            data.decimateLockedRendererIds ??= new List<string>();
            if (!data.decimateLockedRendererIds.Contains(id))
                data.decimateLockedRendererIds.Add(id);
        }

        private static VisualElement TargetTriangleControl(int value, int minimum, int maximum,
            Action<int> changed, string name)
        {
            int safeMinimum = Mathf.Max(1, minimum);
            int safeMaximum = Mathf.Max(maximum, safeMinimum + 1);
            int safeValue = Mathf.Clamp(value, minimum, maximum);
            var label = new Label(safeValue.ToString("N0"));
            label.style.minWidth = 64f;
            label.style.marginLeft = 8f;
            label.style.unityTextAlign = TextAnchor.MiddleRight;
            label.style.whiteSpace = WhiteSpace.NoWrap;
            var slider = new ShikiSlider(safeMinimum, safeMaximum, 1f, safeValue)
            { name = name + "-slider" };
            slider.NumberField.name = name + "-number";
            slider.style.flexGrow = 1f;
            slider.RegisterValueChangedCallback(evt =>
            {
                int next = Mathf.Clamp(Mathf.RoundToInt(evt.newValue), minimum, maximum);
                if (!Mathf.Approximately(evt.newValue, next))
                    slider.SetValueWithoutNotify(next);
                label.text = next.ToString("N0");
                changed?.Invoke(next);
            });
            var row = new VisualElement();
            row.style.flexDirection = FlexDirection.Row;
            row.style.alignItems = Align.Center;
            row.Add(slider);
            row.Add(label);
            return row;
        }

        private void BuildStructureSettings(VisualElement parent)
        {
            Heading(parent, T("page_structure"), T("desc_structure"));

            var blendShapes = new ShikiCard(T("structure_blendshape"));
            blendShapes.AddToClassList("ado-surface");
            parent.Add(blendShapes);
            var blendShapeOptions = new List<VisualElement>();
            blendShapeOptions.Add(AddSwitchRow(blendShapes.Body, "freeze_constant_blendshapes", null,
                profile.freezeConstantBlendShapes,
                value => { profile.freezeConstantBlendShapes = value; CommitProfile(); }));
            blendShapeOptions.Add(AddSwitchRow(blendShapes.Body, "remove_zero_delta_blendshapes", null,
                profile.removeZeroDeltaBlendShapes,
                value => { profile.removeZeroDeltaBlendShapes = value; CommitProfile(); }));
            blendShapeOptions.Add(AddSwitchRow(blendShapes.Body, "merge_equivalent_blendshapes", null,
                profile.mergeEquivalentBlendShapes,
                value => { profile.mergeEquivalentBlendShapes = value; CommitProfile(); }));
            AddSwitchRow(blendShapes.Body, "optimize_blendshapes", "optimize_blendshapes_desc",
                profile.optimizeBlendShapes, value =>
                {
                    profile.optimizeBlendShapes = value;
                    SetEnabled(blendShapeOptions, value);
                    CommitProfile();
                });
            var blendShapeMaster = (VisualElement)blendShapes.Body[blendShapes.Body.childCount - 1];
            blendShapes.Body.RemoveAt(blendShapes.Body.childCount - 1);
            blendShapes.Body.Insert(0, blendShapeMaster);
            SetEnabled(blendShapeOptions, profile.optimizeBlendShapes);

            var skinned = new ShikiCard(T("structure_skinned"));
            skinned.AddToClassList("ado-surface");
            parent.Add(skinned);
            var bounds = OptimizationCommonPanels.FloatControl(profile.smrMergeMaxBoundsVolumeRatio,
                1f, 10f, 0.1f, value =>
                {
                    profile.smrMergeMaxBoundsVolumeRatio = value;
                    CommitProfile();
                }, value => value.ToString("0.0",
                    System.Globalization.CultureInfo.InvariantCulture) + "×");
            bounds.SetEnabled(profile.mergeSkinnedMeshes);
            AddSwitchRow(skinned.Body, "merge_skinned", "merge_skinned_desc", profile.mergeSkinnedMeshes,
                value =>
                {
                    profile.mergeSkinnedMeshes = value;
                    bounds.SetEnabled(value);
                    CommitProfile();
                });
            AddRow(skinned.Body, "smr_merge_bounds", bounds);

            var physBones = new ShikiCard(T("structure_physbone"));
            physBones.AddToClassList("ado-surface");
            parent.Add(physBones);
            var physBoneOptions = new List<VisualElement>();
            var physBoneMode = new ShikiSelect(
                new[] { T("physbone_merge_legacy"), T("physbone_merge_all") },
                Mathf.Clamp(profile.physBoneMergeMode, 0, 1));
            physBoneMode.RegisterValueChangedCallback(evt =>
            {
                profile.physBoneMergeMode = evt.newValue;
                CommitProfile();
            });
            AddRow(physBones.Body, "physbone_merge_mode", physBoneMode, "physbone_merge_mode_desc");
            physBoneOptions.Add(physBoneMode);
            physBoneOptions.Add(AddSwitchRow(physBones.Body, "merge_compatible_physbones", null,
                profile.mergeCompatiblePhysBones,
                value => { profile.mergeCompatiblePhysBones = value; CommitProfile(); }));
            physBoneOptions.Add(AddSwitchRow(physBones.Body, "replace_physbone_end_bones", null,
                profile.replacePhysBoneEndBones,
                value => { profile.replacePhysBoneEndBones = value; CommitProfile(); }));
            physBoneOptions.Add(AddSwitchRow(physBones.Body, "deduplicate_physbone_colliders", null,
                profile.deduplicatePhysBoneColliders,
                value => { profile.deduplicatePhysBoneColliders = value; CommitProfile(); }));
            AddSwitchRow(physBones.Body, "optimize_physbones", "optimize_physbones_desc",
                profile.optimizePhysBones, value =>
                {
                    profile.optimizePhysBones = value;
                    SetEnabled(physBoneOptions, value);
                    CommitProfile();
                });
            var physBoneMaster = (VisualElement)physBones.Body[physBones.Body.childCount - 1];
            physBones.Body.RemoveAt(physBones.Body.childCount - 1);
            physBones.Body.Insert(0, physBoneMaster);
            SetEnabled(physBoneOptions, profile.optimizePhysBones);

            var textures = new ShikiCard(T("structure_textures"));
            textures.AddToClassList("ado-surface");
            parent.Add(textures);
            var textureOptions = new List<VisualElement>();
            textureOptions.Add(AddSwitchRow(textures.Body, "remove_unused_texture_properties", null,
                profile.removeUnusedTextureProperties,
                value => { profile.removeUnusedTextureProperties = value; CommitProfile(); }));
            textureOptions.Add(AddSwitchRow(textures.Body, "simplify_solid_textures", null,
                profile.simplifySolidAndFlatTextures,
                value => { profile.simplifySolidAndFlatTextures = value; CommitProfile(); }));
            textureOptions.Add(AddSwitchRow(textures.Body, "deduplicate_textures", null,
                profile.deduplicateTextures,
                value => { profile.deduplicateTextures = value; CommitProfile(); }));
            textureOptions.Add(AddSwitchRow(textures.Body, "crop_unused_texture_uv", null,
                profile.cropUnusedTextureUv,
                value => { profile.cropUnusedTextureUv = value; CommitProfile(); }));
            var memory = OptimizationCommonPanels.FloatControl(profile.targetTextureMemoryMB, 0f, 512f, 1f,
                value =>
                {
                    profile.targetTextureMemoryMB = Mathf.Round(value);
                    CommitProfile();
                },
                value => value <= 0f
                    ? T("texture_memory_none")
                    : F("mb_value", Mathf.RoundToInt(value)));
            textureOptions.Add(AddRow(textures.Body, "texture_memory_budget", memory,
                "texture_memory_budget_desc"));
            AddSwitchRow(textures.Body, "optimize_textures", "optimize_textures_desc",
                profile.optimizeTextures, value =>
                {
                    profile.optimizeTextures = value;
                    SetEnabled(textureOptions, value);
                    CommitProfile();
                });
            var textureMaster = (VisualElement)textures.Body[textures.Body.childCount - 1];
            textures.Body.RemoveAt(textures.Body.childCount - 1);
            textures.Body.Insert(0, textureMaster);
            SetEnabled(textureOptions, profile.optimizeTextures);

            var materials = new ShikiCard(T("structure_materials"));
            materials.AddToClassList("ado-surface");
            parent.Add(materials);
            var materialOptions = new List<VisualElement>();
            materialOptions.Add(AddSwitchRow(materials.Body, "merge_equivalent_materials", null,
                profile.mergeEquivalentMaterials,
                value => { profile.mergeEquivalentMaterials = value; CommitProfile(); }));
            materialOptions.Add(AddSwitchRow(materials.Body, "atlas_compatible_materials", null,
                profile.atlasCompatibleMaterials,
                value => { profile.atlasCompatibleMaterials = value; CommitProfile(); }));
            var atlasSizes = new[] { 512, 1024, 2048, 4096, 8192 };
            if (Array.IndexOf(atlasSizes, profile.atlasMaxSize) < 0)
                atlasSizes = atlasSizes.Append(profile.atlasMaxSize).OrderBy(n => n).ToArray();
            var atlasSize = OptimizationCommonPanels.Select(
                atlasSizes.Select(n => n.ToString()).ToArray(),
                Mathf.Max(0, Array.IndexOf(atlasSizes, profile.atlasMaxSize)), value =>
                {
                    profile.atlasMaxSize = atlasSizes[value];
                    CommitProfile();
                });
            materialOptions.Add(AddRow(materials.Body, "atlas_max_size", atlasSize));
            materialOptions.Add(AddRow(materials.Body, "atlas_padding",
                OptimizationCommonPanels.IntControl(profile.atlasPadding, 0, 16, 1,
                    value => { profile.atlasPadding = value; CommitProfile(); }, " px")));
            AddSwitchRow(materials.Body, "optimize_materials", "optimize_materials_desc",
                profile.optimizeMaterials, value =>
                {
                    profile.optimizeMaterials = value;
                    SetEnabled(materialOptions, value);
                    CommitProfile();
                });
            var materialMaster = (VisualElement)materials.Body[materials.Body.childCount - 1];
            materials.Body.RemoveAt(materials.Body.childCount - 1);
            materials.Body.Insert(0, materialMaster);
            BuildMaterialMergeRules(parent, materialOptions);
            SetEnabled(materialOptions, profile.optimizeMaterials);
        }

        private void BuildMaterialMergeRules(VisualElement parent, List<VisualElement> materialOptions)
        {
            var card = new ShikiCard(T("material_rules"), T("material_rules_desc"));
            card.AddToClassList("ado-surface");
            parent.Add(card);
            materialOptions.Add(card);
            if (!targetAvatar)
            {
                card.Body.Add(new Label(T("status_choose_avatar")));
                return;
            }

            var materials = new List<Material>();
            foreach (var renderer in targetAvatar.GetComponentsInChildren<Renderer>(true))
            {
                if (!renderer) continue;
                foreach (var material in renderer.sharedMaterials)
                    if (material && !materials.Contains(material)) materials.Add(material);
            }
            materials.Sort((left, right) =>
            {
                int byName = string.Compare(left.name, right.name, StringComparison.Ordinal);
                if (byName != 0) return byName;
                return string.Compare(AssetDatabase.GetAssetPath(left), AssetDatabase.GetAssetPath(right),
                    StringComparison.Ordinal);
            });
            if (materials.Count == 0)
            {
                card.Body.Add(new Label(T("material_no_materials")));
                return;
            }

            profile.materialMergeRules ??= new List<AdoMaterialRule>();
            foreach (var material in materials)
            {
                string path = AssetDatabase.GetAssetPath(material);
                string guid = string.IsNullOrEmpty(path) ? "" : AssetDatabase.AssetPathToGUID(path);
                var row = new VisualElement();
                row.style.flexDirection = FlexDirection.Row;
                row.style.alignItems = Align.Center;
                row.style.marginBottom = 4f;

                var info = new VisualElement();
                info.style.flexGrow = 1f;
                info.style.minWidth = 0f;
                var name = new Label(material.name) { displayTooltipWhenElided = true };
                name.tooltip = string.IsNullOrEmpty(path) ? material.name : path;
                info.Add(name);
                if (!string.IsNullOrEmpty(path))
                {
                    var pathLabel = new Label(path);
                    pathLabel.AddToClassList("ado-description");
                    pathLabel.style.whiteSpace = WhiteSpace.NoWrap;
                    info.Add(pathLabel);
                }
                row.Add(info);

                var rule = FindMaterialMergeRule(guid, path, material.name);
                int policy = rule != null ? Mathf.Clamp(rule.policy, 0, 2) : 0;
                var policySelect = new ShikiSelect(new[]
                {
                    T("material_policy_auto"), T("material_policy_never"), T("material_policy_group")
                }, policy) { name = "ado-material-policy-" + material.name };
                policySelect.style.width = 148f;
                policySelect.style.marginLeft = 8f;
                SetSelectTooltip(policySelect);
                var groupField = new TextField
                {
                    value = rule?.groupId ?? "",
                    isDelayed = true,
                    tooltip = T("material_group_desc")
                };
                groupField.style.width = 140f;
                groupField.style.marginLeft = 8f;
                groupField.style.display = policy == 2 ? DisplayStyle.Flex : DisplayStyle.None;

                policySelect.RegisterValueChangedCallback(evt =>
                {
                    var current = FindOrCreateMaterialMergeRule(guid, path, material.name);
                    current.policy = evt.newValue;
                    CommitProfile();
                    BuildUi();
                });
                groupField.RegisterValueChangedCallback(evt =>
                {
                    var current = FindOrCreateMaterialMergeRule(guid, path, material.name);
                    current.groupId = evt.newValue ?? "";
                    CommitProfile();
                });
                row.Add(policySelect);
                row.Add(groupField);
                card.Body.Add(row);
            }
        }

        private AdoMaterialRule FindMaterialMergeRule(string guid, string path, string name) =>
            profile.materialMergeRules?.Find(rule => MaterialRuleMatches(rule, guid, path, name));

        private AdoMaterialRule FindOrCreateMaterialMergeRule(string guid, string path, string name)
        {
            profile.materialMergeRules ??= new List<AdoMaterialRule>();
            var rule = FindMaterialMergeRule(guid, path, name);
            if (rule != null) return rule;
            rule = new AdoMaterialRule
            {
                materialGuid = guid ?? "",
                materialPath = path ?? "",
                materialName = name ?? ""
            };
            profile.materialMergeRules.Add(rule);
            return rule;
        }

        private static bool MaterialRuleMatches(AdoMaterialRule rule, string guid, string path, string name)
        {
            if (rule == null) return false;
            if (!string.IsNullOrEmpty(rule.materialGuid))
                return string.Equals(rule.materialGuid, guid, StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(rule.materialPath))
                return string.Equals(rule.materialPath, path, StringComparison.OrdinalIgnoreCase);
            return !string.IsNullOrEmpty(rule.materialName) &&
                   string.Equals(rule.materialName, name, StringComparison.Ordinal);
        }

        private static void SetEnabled(List<VisualElement> controls, bool enabled)
        {
            if (controls == null) return;
            foreach (var control in controls) control?.SetEnabled(enabled);
        }

        private VisualElement AddRow(VisualElement parent, string labelKey, VisualElement control,
            string descriptionKey = null)
        {
            var row = new ShikiFormRow(T(labelKey), descriptionKey != null ? T(descriptionKey) : null,
                null, control);
            parent.Add(row);
            return row;
        }

        private VisualElement AddSwitchRow(VisualElement parent, string labelKey, string descriptionKey,
            bool value, Action<bool> changed)
        {
            var control = OptimizationCommonPanels.Switch(value, changed);
            AddRow(parent, labelKey, control, descriptionKey);
            return control;
        }

        private ShikiCard Surface()
        {
            var card = new ShikiCard(null);
            card.Header.style.display = DisplayStyle.None;
            card.AddToClassList("ado-surface");
            return card;
        }

        private void BuildTargetRankPanel(VisualElement content)
        {
            Heading(content, T("target_rank_title"));
            var intro = new ShikiCard(null);
            intro.Header.style.display = DisplayStyle.None;
            intro.AddToClassList("ado-surface");
            intro.Body.Add(new Label(T("target_rank_desc")));
            content.Add(intro);

            var platform = new ShikiSelect(PlatformKeys.Select(T).ToArray(),
                Mathf.Clamp(profile.targetPlatform, 0, 3));
            platform.RegisterValueChangedCallback(evt =>
            {
                profile.targetPlatform = evt.newValue;
                InvalidateAutoPlan();
                QueueStateSave();
                BuildUi();
            });
            content.Add(new ShikiFormRow(T("platform"), T("platform_desc"), null, platform));

            var platformKind = (AdoPerformancePlatform)Mathf.Clamp(profile.targetPlatform, 0, 3);
            if (platformKind == AdoPerformancePlatform.Cluster)
            {
                var vrm1 = new ShikiSwitch();
                vrm1.SetValueWithoutNotify(profile.clusterVrm1);
                vrm1.RegisterValueChangedCallback(evt =>
                {
                    profile.clusterVrm1 = evt.newValue;
                    InvalidateAutoPlan();
                    QueueStateSave();
                    BuildUi();
                });
                content.Add(new ShikiFormRow(T("cluster_vrm1"), T("cluster_vrm1_desc"), null, vrm1));
            }

            var rank = new ShikiSelect(RankKeys.Select(T).ToArray(), Mathf.Clamp(profile.targetRank, 0, 3));
            rank.RegisterValueChangedCallback(evt =>
            {
                profile.targetRank = evt.newValue;
                InvalidateAutoPlan();
                QueueStateSave();
                BuildUi();
            });
            content.Add(new ShikiFormRow(T("rank"), T("rank_desc"), null, rank));

            var rankProfile = PerformanceRankProfile.CreateDefault();
            var custom = platformKind == AdoPerformancePlatform.Custom ? rankProfile.custom : null;
            var budget = custom ?? rankProfile.GetBudget(platformKind,
                (AdoPerformanceRank)Mathf.Clamp(profile.targetRank, 0, 3), profile.clusterVrm1);
            var budgetCard = new ShikiCard(T("budget"), budget.label);
            budgetCard.AddToClassList("ado-surface");
            targetBudget = budget;
            targetBudgetMetricsHost = new VisualElement { name = "ado-target-budget-metrics" };
            targetBudgetMetricsHost.AddToClassList("ado-budget");
            PopulateTargetRankMetrics(targetBudgetMetricsHost);
            budgetCard.Body.Add(targetBudgetMetricsHost);
            content.Add(budgetCard);

            autoPlanButton = new ShikiButton(T("auto_plan"), ShikiButtonVariant.Primary,
                onClick: RequestAutoPlanTarget);
            content.Add(autoPlanButton);
            autoPlanStatus = new Label { name = "ado-auto-plan-status" };
            autoPlanStatus.AddToClassList("ado-description");
            autoPlanStatus.style.whiteSpace = WhiteSpace.Normal;
            content.Add(autoPlanStatus);
            planResultHost = new VisualElement { name = "ado-auto-plan-result" };
            content.Add(planResultHost);
            UpdateAutoPlanStatus();
            RenderPlanResult();
        }

        private string PlanKey() => targetAvatar
            ? targetAvatar.GetInstanceID() + "|" + JsonUtility.ToJson(profile)
            : null;

        private bool IsPlanKeyCurrent(string key) =>
            targetAvatar && !string.IsNullOrEmpty(key) &&
            string.Equals(key, PlanKey(), StringComparison.Ordinal);

        private void RequestAutoPlanTarget()
        {
            if (working || !targetAvatar) return;
            string key = PlanKey();
            if (string.Equals(key, planScanKey, StringComparison.Ordinal) &&
                (planScan != null || planRequestPending))
            {
                UpdateAutoPlanStatus();
                return;
            }

            CancelAutoPlanScan();
            if (lastPlan != null && !string.Equals(key, lastPlanKey, StringComparison.Ordinal))
            {
                lastPlan = null;
                lastPlanKey = null;
                RenderPlanResult();
            }
            planError = null;
            planScanKey = key;
            planRequestPending = true;
            planProgress = 0f;
            UpdateAutoPlanStatus();
            planScheduler.Schedule(_ => StartAutoPlanScan(key));
        }

        private void StartAutoPlanScan(string key)
        {
            planRequestPending = false;
            if (state == null || !IsPlanKeyCurrent(key))
            {
                if (string.Equals(key, planScanKey, StringComparison.Ordinal))
                    planScanKey = null;
                UpdateAutoPlanStatus();
                return;
            }

            try
            {
                var rankProfile = PerformanceRankProfile.CreateDefault();
                var platform = (AdoPerformancePlatform)Mathf.Clamp(profile.targetPlatform, 0, 3);
                var rank = (AdoPerformanceRank)Mathf.Clamp(profile.targetRank, 0, 3);
                var custom = platform == AdoPerformancePlatform.Custom ? rankProfile.custom : null;
                planScan = AdoAutoBudgetPlanner.CreatePlan(targetAvatar, profile, rankProfile,
                    platform, rank, custom, profile.clusterVrm1);
                planProgress = 0f;
            }
            catch (Exception error)
            {
                planScan = null;
                planScanKey = null;
                planError = error.Message;
                Debug.LogException(error);
            }
            UpdateAutoPlanStatus();
        }

        private void CancelAutoPlanScan()
        {
            planScheduler.Cancel();
            if (planScan != null)
            {
                planScan.Cancel();
                planScan = null;
            }
            planRequestPending = false;
            planScanKey = null;
            planProgress = 0f;
            UpdateAutoPlanStatus();
        }

        private void InvalidateAutoPlan()
        {
            CancelAutoPlanScan();
            planError = null;
            lastPlan = null;
            lastPlanKey = null;
            RenderPlanResult();
        }

        private void PollAutoPlanScan()
        {
            if (planScan == null) return;
            try
            {
                bool done = planScan.Step();
                planProgress = planScan.Progress;
                if (!done)
                {
                    if (EditorApplication.timeSinceStartup - planNotifyTime >= 0.08d)
                    {
                        planNotifyTime = EditorApplication.timeSinceStartup;
                        UpdateAutoPlanStatus();
                    }
                    return;
                }

                var scan = planScan;
                planScan = null;
                if (!scan.IsCancelled && scan.IsComplete && scan.Result != null &&
                    IsPlanKeyCurrent(planScanKey))
                {
                    lastPlan = scan.Result;
                    lastPlanKey = planScanKey;
                    AdoAutoBudgetPlanner.ApplyToProfile(profile, lastPlan);
                    QueueStateSave();
                    planError = null;
                    planProgress = 1f;
                }
            }
            catch (Exception error)
            {
                planScan = null;
                planError = error.Message;
                Debug.LogException(error);
            }

            planScanKey = null;
            planRequestPending = false;
            if (currentPage == AdoPage.TargetRank || currentPage == AdoPage.Polygons) BuildUi();
            else UpdateAutoPlanStatus();
        }

        private void UpdateAutoPlanStatus()
        {
            if (autoPlanStatus != null)
            {
                if (planScan != null || planRequestPending)
                {
                    autoPlanStatus.style.display = DisplayStyle.Flex;
                    autoPlanStatus.text = WorkingText(planProgress);
                }
                else if (!string.IsNullOrEmpty(planError))
                {
                    autoPlanStatus.style.display = DisplayStyle.Flex;
                    autoPlanStatus.text = F("status_failed", planError);
                }
                else
                {
                    autoPlanStatus.style.display = DisplayStyle.None;
                    autoPlanStatus.text = string.Empty;
                }
            }
            if (autoPlanButton != null)
                autoPlanButton.SetEnabled(!working && targetAvatar != null &&
                                          planScan == null && !planRequestPending);
        }

        private void RenderPlanResult()
        {
            if (planResultHost == null) return;
            planResultHost.Clear();
            if (lastPlan == null) return;
            planResultHost.Add(new Label(lastPlan.TargetAchieved ? T("predicted_ok") : T("predicted_ng")));
            if (lastPlan.AppliedOptimizations.Count > 0)
                planResultHost.Add(new Label(T("applied_optimizations") + ": " +
                    string.Join(", ", lastPlan.AppliedOptimizations)));
            foreach (var unmet in lastPlan.UnmetReasons)
            {
                planResultHost.Add(new ShikiAlert(ShikiAlertVariant.Warning,
                    F("unmet_title", MetricLabel(unmet.metric)),
                    F("unmet_detail", unmet.current, unmet.limit)));
            }
        }

        private void BuildSafetyPanel(VisualElement content)
        {
            Heading(content, T("safety_title"), T("safety_desc"));
            safetyStatus = new Label { name = "ado-safety-status" };
            safetyStatus.AddToClassList("ado-description");
            safetyStatus.style.whiteSpace = WhiteSpace.Normal;
            content.Add(safetyStatus);
            safetyHost = new VisualElement { name = "ado-safety-host" };
            content.Add(safetyHost);

            if (!targetAvatar)
            {
                CancelAnalysisScan();
                lastGraph = null;
                graphKey = null;
                analysisError = null;
                RenderSafetyState();
                return;
            }

            if (lastGraph != null && string.Equals(graphKey, AnalysisKey(), StringComparison.Ordinal))
                RenderSafetyState();
            else
                RequestAnalysis();
        }

        private void BuildReportPanel(VisualElement content)
        {
            Heading(content, T("page_report"), T("desc_report"));
            if (lastReport == null)
            {
                content.Add(new ShikiAlert(ShikiAlertVariant.Info, T("report_no_run"), null));
                return;
            }
            var summary = new Label(F("report_summary", lastReport.passes.Count, lastReport.findings.Count));
            summary.AddToClassList("ado-description");
            summary.style.marginBottom = 12f;
            content.Add(summary);
            var passes = new ShikiCard(T("report_passes"));
            passes.AddToClassList("ado-surface");
            foreach (var pass in lastReport.passes)
            {
                var row = new Label(F("report_pass_row", pass.passName, pass.durationMs,
                    pass.trianglesDelta, pass.bonesDelta));
                row.AddToClassList("ado-report-row");
                passes.Body.Add(row);
            }
            content.Add(passes);
            var findings = new ShikiCard(T("report_findings"));
            findings.AddToClassList("ado-surface");
            foreach (var finding in lastReport.findings)
            {
                string message = FormatFindingMessage(finding);
                var row = new Label(F("report_finding_row", SeverityLabel(finding.severity),
                    finding.code, message));
                row.AddToClassList("ado-report-row");
                findings.Body.Add(row);
            }
            content.Add(findings);
        }

        internal static string FormatFindingMessage(OptimizationFinding finding)
        {
            if (finding == null) return string.Empty;
            string baseKey = "finding." + finding.code;
            if (!AdoLocalizer.HasKey(baseKey)) return finding.message ?? string.Empty;
            string message = AdoLocalizer.Get(baseKey);
            string detailKey = baseKey + ".detail";
            if (AdoLocalizer.HasKey(detailKey))
            {
                string detail = finding.messageArgs != null && finding.messageArgs.Length > 0
                    ? AdoLocalizer.Format(detailKey, (object[])finding.messageArgs)
                    : AdoLocalizer.Get(detailKey);
                if (!string.IsNullOrEmpty(detail)) message = message + "\n" + detail;
            }
            else if (!string.IsNullOrEmpty(finding.message))
            {
                message = message + "\n" + finding.message;
            }
            return message;
        }

        private void OpenAvatarPicker()
        {
            var dialog = new ShikiDialog(T("choose_avatar"), T("close"));
            var field = new ObjectField(T("avatar_field"))
            {
                objectType = typeof(GameObject),
                allowSceneObjects = true
            };
            field.SetValueWithoutNotify(targetAvatar);
            dialog.Body.Add(field);
            dialog.Body.Add(new Label(T("avatar_picker")));
            dialog.Footer.Add(new ShikiButton(T("apply"), ShikiButtonVariant.Primary, onClick: () =>
            {
                dialog.Close();
                SetAvatar(field.value as GameObject);
            }));
            dialog.Show(shell, avatarChip);
        }

        private static GameObject DraggedAvatar() => DragAndDrop.objectReferences.Length == 1
            ? DragAndDrop.objectReferences[0] as GameObject
            : null;

        private void UpdateAvatarChip()
        {
            if (avatarChip == null) return;
            string name = targetAvatar ? targetAvatar.name : T("choose_avatar");
            string details = string.Empty;
            if (targetAvatar)
            {
                EnsureMetrics();
                if (cachedMetrics != null)
                    details = F("chip_info", cachedMetrics.renderers, cachedMetrics.triangles);
            }
            avatarChip.SetContent(name, details, targetAvatar
                ? (string.IsNullOrEmpty(details) ? name : name + " - " + details)
                : T("avatar_picker"));
        }

        private void UpdateSidebarIndicators()
        {
            if (sidebar == null) return;
            int errors = lastReport == null ? 0 :
                lastReport.findings.FindAll(f => f.severity == OptimizationSeverity.Error).Count;
            sidebar.SetItemIndicator(AdoPage.Report.ToString(), errors > 0 ? ShikiStatus.Error : null,
                errors > 0 ? errors : (int?)null);
            int unresolved = lastGraph?.UnresolvedEntries.Count ?? 0;
            sidebar.SetItemIndicator(AdoPage.Safety.ToString(), unresolved > 0 ? ShikiStatus.Warning : null,
                unresolved > 0 ? unresolved : (int?)null);
        }

        private void SelectPage(AdoPage page)
        {
            currentPage = page;
            state.page = (int)page;
            sidebarCollapsed = shell != null ? shell.Sidebar.UserCollapsed : sidebarCollapsed;
            state.sidebarCollapsed = sidebarCollapsed;
            QueueStateSave();
            BuildUi();
        }

        private void RunStandalone()
        {
            if (working || !targetAvatar) return;
            CancelRun();
            CancelAnalysisScan();
            CancelAutoPlanScan();
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            runCts = cts;
            working = true;
            progressStage = "optimize";
            progressFraction = null;
            UpdateStatus();
            shell.schedule.Execute(() =>
            {
                if (runCts != cts) return;
                BeginStandalone(cts, token);
            }).StartingIn(32);
        }

        private void BeginStandalone(CancellationTokenSource cts, CancellationToken token)
        {
            if (runCts != cts) return;
            try
            {
                standaloneOperation = AdoStandaloneBuilder.BeginBuildCopy(targetAvatar, profile, token);
                standaloneStatusTime = 0d;
                progressFraction = standaloneOperation.Progress;
                progressStage = standaloneOperation.CurrentPass ?? "optimize";
                EditorApplication.update -= PollStandalone;
                EditorApplication.update += PollStandalone;
                UpdateStatus();
            }
            catch (OperationCanceledException)
            {
                FinishStandalone(true, false, null, null);
            }
            catch (Exception error)
            {
                FinishStandalone(false, false, null, error);
            }
        }

        private void PollStandalone()
        {
            var operation = standaloneOperation;
            if (operation == null)
            {
                EditorApplication.update -= PollStandalone;
                return;
            }

            try
            {
                bool done = operation.Poll();
                progressFraction = operation.Progress;
                progressStage = operation.CurrentPass ?? "optimize";
                if (!done)
                {
                    if (EditorApplication.timeSinceStartup - standaloneStatusTime >= 0.08d)
                    {
                        standaloneStatusTime = EditorApplication.timeSinceStartup;
                        UpdateStatus();
                    }
                    return;
                }

                standaloneOperation = null;
                EditorApplication.update -= PollStandalone;
                var report = operation.Report;
                string path = operation.PrefabPath;
                bool canceled = operation.IsCanceled;
                Exception error = operation.IsFaulted ? operation.Error : null;
                operation.Dispose();

                if (canceled)
                {
                    FinishStandalone(true, false, null, null);
                }
                else if (error != null)
                {
                    FinishStandalone(false, false, null, error);
                }
                else
                {
                    lastReport = report;
                    RefreshAnalysis();
                    FinishStandalone(false, true, path, null);
                }
            }
            catch (OperationCanceledException)
            {
                standaloneOperation = null;
                EditorApplication.update -= PollStandalone;
                operation.Dispose();
                FinishStandalone(true, false, null, null);
            }
            catch (Exception error)
            {
                standaloneOperation = null;
                EditorApplication.update -= PollStandalone;
                operation.Dispose();
                FinishStandalone(false, false, null, error);
            }
        }

        private void FinishStandalone(bool canceled, bool succeeded, string path, Exception error)
        {
            if (canceled)
            {
                lastStatus = ShikiStatus.Warning;
                lastStatusText = T("status_cancelled");
            }
            else if (error != null)
            {
                Debug.LogException(error);
                lastStatus = ShikiStatus.Error;
                lastStatusText = F("status_failed", error.Message);
            }
            else
            {
                lastStatus = ShikiStatus.Ok;
                lastStatusText = F("status_standalone_done", path);
            }

            if (runCts != null)
            {
                runCts.Dispose();
                runCts = null;
            }
            working = false;
            progressStage = null;
            progressFraction = null;
            if (shell == null) return;

            UpdateStatus();
            BuildUi();
            if (!succeeded || string.IsNullOrEmpty(path)) return;
            var toast = new ShikiToast(ShikiToastVariant.Success, T("status_ready"),
                F("status_standalone_done", path));
            toast.AddAction(T("open_package_folder"),
                () => EditorUtility.RevealInFinder(path));
            shell.Toasts.Show(toast);
        }

        private void CancelRun()
        {
            if (runCts == null && standaloneOperation == null) return;
            runCts?.Cancel();
            if (standaloneOperation != null)
            {
                standaloneOperation.Cancel();
                if (statusBar != null) UpdateStatus();
                return;
            }
            if (runCts != null)
            {
                runCts.Dispose();
                runCts = null;
            }
            working = false;
            if (statusBar != null) UpdateStatus();
        }

        private void AttachComponent()
        {
            if (!targetAvatar) return;
            var component = AdoRunner.FindOptimizerComponent(targetAvatar);
            if (component == null)
            {
                component = Undo.AddComponent<AdoAvatarOptimizer>(targetAvatar);
            }
            else
            {
                Undo.RecordObject(component, T("action_attach"));
            }
            component.profile = JsonUtility.FromJson<AdoProfileData>(JsonUtility.ToJson(profile));
            EditorUtility.SetDirty(component);
            if (PrefabUtility.IsPartOfPrefabInstance(component))
                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
            lastStatus = ShikiStatus.Ok;
            lastStatusText = T("status_attached");
            UpdateStatus();
            shell.Toasts.Show(new ShikiToast(ShikiToastVariant.Success, T("status_ready"),
                T("status_attached")));
        }

        private void UpdateStatus()
        {
            if (statusBar == null) return;
            if (working)
            {
                statusBar.SetStatus(ShikiStatus.Working, string.Empty);
                statusBar.SetProgress(progressFraction, progressStage == "optimize"
                    ? T("status_working") : progressStage ?? string.Empty, CancelRun);
            }
            else
            {
                string message = !targetAvatar ? T("status_choose_avatar")
                    : lastStatusText ?? T("status_ready");
                statusBar.SetStatus(targetAvatar ? lastStatus : ShikiStatus.Warning, message);
            }
            if (attachButton != null) attachButton.SetEnabled(!working && targetAvatar != null);
            if (optimizeButton != null)
            {
                optimizeButton.SetEnabled(!working && targetAvatar != null);
                // The beam marks the one primary action; it is removed while working or without an avatar.
                optimizeButton.Beam = !working && targetAvatar != null;
            }
            if (shell != null)
            {
                shell.MainContent.SetEnabled(!working);
                shell.HeaderRight.SetEnabled(!working);
            }
            if (avatarChip != null) avatarChip.SetEnabled(!working);
            UpdateAutoPlanStatus();
        }

        private OptimizationConfig ToConfig() => AdoRunner.ToCoreConfig(profile);

        private void CommitProfile()
        {
            InvalidateAutoPlan();
            QueueStateSave();
            previewPanel?.View.SettingsChanged();
            polygonPreview?.RequestRefresh();
        }

        private void CommitConfig() => CommitConfig(ToConfig());

        private void CommitConfig(OptimizationConfig config)
        {
            if (config == null) return;
            SyncFromConfig(config);
            CommitProfile();
        }

        /// <summary>
        /// Copies every core field back into the profile. This mirrors
        /// <see cref="AdoRunner.ToCoreConfig"/>; profile-only planner state (target platform/rank,
        /// Cluster seams) has no core counterpart here and is deliberately left untouched. A test
        /// pins the round trip so a new core field cannot be silently dropped again (survey E.3).
        /// </summary>
        private void SyncFromConfig(OptimizationConfig config)
        {
            if (config == null) return;
            profile.reducePolygons = config.reducePolygons;
            profile.decimatePolygons = config.decimatePolygons;
            profile.appearanceAwareReduction = config.appearanceAwareReduction;
            profile.decimateRatio = config.decimateRatio;
            profile.decimateTargetTriangles = config.decimateTargetTriangles;
            profile.targetTriangles = config.appearanceTargetTriangles;
            bool performancePriority = MeshDecimationRules.IsPerformancePriority(config);
            bool wasPerformancePriority = profile.decimatePerformancePriority;
            profile.decimatePerformancePriority = performancePriority;
            // Performance priority forces the absolute path when it maps back to the core config.
            // When the profile already carried that mode, keep the stored ratio/target switch;
            // otherwise the derived auto-adjust value must not leak into a fresh import.
            profile.decimateAutoAdjust = performancePriority && !wasPerformancePriority &&
                                         config.reducePolygons && config.decimatePolygons
                ? false
                : config.decimateAutoAdjust;
            profile.decimatePreserveSeams = config.decimatePreserveSeams;
            profile.decimateDisabledRendererIds = Copy(config.decimateDisabledRendererIds);
            profile.decimateLockedRendererIds = Copy(config.decimateLockedRendererIds);
            profile.decimateAutoManagedRendererIds = Copy(config.decimateAutoManagedRendererIds);
            profile.defaultMeshProtection = (int)config.defaultMeshProtection;
            profile.decimateSelectedOnly = config.decimateSelectedOnly;
            profile.decimateRendererIds = Copy(config.decimateRendererIds);
            profile.appearance = ToAdoAppearance(config.appearance);

            profile.removeHiddenObjects = config.removeHiddenObjects;
            profile.removeCoveredFaces = config.removeCoveredFaces;
            profile.checkCoveredFacesInPoses = config.checkCoveredFacesInPoses;
            profile.coverMaxDistance = config.coverMaxDistance;
            profile.coverBoundaryRings = config.coverBoundaryRings;
            profile.coverProtectMorphVertices = config.coverProtectMorphVertices;

            profile.compactMeshes = config.compactMeshes;
            profile.preserveBlendShapesDuringOptimization = config.preserveBlendShapesDuringOptimization;
            profile.trimUnusedSkinBones = config.trimUnusedSkinBones;
            profile.optimizeBlendShapes = config.optimizeBlendShapes;
            profile.freezeConstantBlendShapes = config.freezeConstantBlendShapes;
            profile.removeZeroDeltaBlendShapes = config.removeZeroDeltaBlendShapes;
            profile.mergeEquivalentBlendShapes = config.mergeEquivalentBlendShapes;
            profile.mergeSkinnedMeshes = config.mergeSkinnedMeshes;
            profile.smrMergeMaxBoundsVolumeRatio = config.smrMergeMaxBoundsVolumeRatio;
            profile.optimizePhysBones = config.optimizePhysBones;
            profile.mergeCompatiblePhysBones = config.mergeCompatiblePhysBones;
            profile.physBoneMergeMode = (int)config.physBoneMergeMode;
            profile.replacePhysBoneEndBones = config.replacePhysBoneEndBones;
            profile.deduplicatePhysBoneColliders = config.deduplicatePhysBoneColliders;

            profile.boneMergeMode = (int)config.boneMergeMode;
            profile.selectedBoneMergePaths = Copy(config.selectedBoneMergePaths);
            profile.boneRemainingRatio = config.boneRemainingRatio;
            profile.boneAutoMaxAverageWeight = config.boneAutoMaxAverageWeight;
            profile.preserveHumanoidBones = config.preserveHumanoidBones;
            profile.autoBoneMergeOutfitOnly = config.autoBoneMergeOutfitOnly;
            profile.allowUnsafeBodyBoneMerge = config.allowUnsafeBodyBoneMerge;
            profile.preservePhysicsBones = config.preservePhysicsBones;
            profile.preserveConstraintBones = config.preserveConstraintBones;
            profile.preserveAnimatedBones = config.preserveAnimatedBones;
            profile.preserveBranchingBones = config.preserveBranchingBones;
            profile.removeMergedBoneTransforms = config.removeMergedBoneTransforms;

            profile.resizeTextures = config.resizeTextures;
            profile.maxTextureSize = config.maxTextureSize;
            profile.decimationQualityMode = (int)config.decimationQualityMode;
            profile.removeUnusedTextureProperties = config.removeUnusedTextureProperties;
            profile.simplifySolidAndFlatTextures = config.simplifySolidAndFlatTextures;
            profile.deduplicateTextures = config.deduplicateTextures;
            profile.cropUnusedTextureUv = config.cropUnusedTextureUv;
            profile.targetTextureMemoryMB = config.targetTextureMemoryMB;
            profile.optimizeMaterials = config.optimizeMaterials;
            profile.mergeEquivalentMaterials = config.mergeEquivalentMaterials;
            profile.atlasCompatibleMaterials = config.atlasCompatibleMaterials;
            profile.atlasMaxSize = config.atlasMaxSize;
            profile.atlasPadding = config.atlasPadding;
            profile.materialMergeRules = config.materialMergeRules?.Where(rule => rule != null)
                .Select(ToAdoMaterialRule).ToList() ?? new List<AdoMaterialRule>();
            profile.optimizeTextures = config.optimizeTextures;

            profile.conservativeReferenceProtection = config.conservativeReferenceProtection;
            profile.meshRules = config.meshRules?.Where(rule => rule != null).Select(ToAdoRule).ToList()
                                ?? new List<AdoMeshRule>();
            profile.excludedObjectIds = Copy(config.excludedObjectIds);
            profile.disabledPhysBoneIds = Copy(config.disabledPhysBoneIds);
            profile.outputFolder = config.outputFolder;
        }

        private static AdoMaterialRule ToAdoMaterialRule(MaterialMergeRule rule)
        {
            if (rule == null) return null;
            return new AdoMaterialRule
            {
                materialGuid = rule.materialGuid ?? "",
                materialPath = rule.materialPath ?? "",
                materialName = rule.materialName ?? "",
                policy = (int)rule.policy,
                groupId = rule.groupId ?? ""
            };
        }

        private static AdoAppearanceSettings ToAdoAppearance(AppearanceReductionConfig config)
        {
            if (config == null) return new AdoAppearanceSettings();
            return new AdoAppearanceSettings
            {
                maxSurfaceError = config.maxSurfaceError,
                maxDeformationError = config.maxDeformationError,
                maxUvError = config.maxUvError,
                maxNormalAngle = config.maxNormalAngle,
                samplesPerMesh = config.samplesPerMesh
            };
        }

        private static AdoMeshRule ToAdoRule(MeshOptimizationRule rule)
        {
            if (rule == null) return null;
            return new AdoMeshRule
            {
                rendererId = rule.rendererId ?? "",
                useCustomProtection = rule.useCustomProtection,
                protection = (int)rule.protection,
                occlusionRole = (int)rule.occlusionRole,
                coverUseCurrentMorphPose = rule.coverUseCurrentMorphPose,
                coverTightFit = rule.coverTightFit,
                coverFixedBlendShapes = Copy(rule.coverFixedBlendShapes),
                triangleRatio = rule.triangleRatio,
                maxEdgeLength = rule.maxEdgeLength,
                useCustomDecimateRatio = rule.useCustomDecimateRatio,
                decimateRatio = rule.decimateRatio,
                useTargetTriangles = rule.useTargetTriangles,
                targetTriangles = rule.targetTriangles,
                removeInsideBox = rule.removeInsideBox,
                localRemovalBox = rule.localRemovalBox,
                removalBoxes = rule.removalBoxes?.Where(box => box != null)
                    .Select(box => new AdoRemovalBoxRule
                    {
                        name = box.name,
                        enabled = box.enabled,
                        bounds = box.bounds
                    }).ToList() ?? new List<AdoRemovalBoxRule>(),
                protectBlendShapes = rule.protectBlendShapes
            };
        }

        private static List<string> Copy(List<string> values) =>
            values == null ? new List<string>() : new List<string>(values);

        private void QueueStateSave()
        {
            if (state == null) return;
            saveQueued = true;
            saveDeadline = EditorApplication.timeSinceStartup + 0.4;
            EditorApplication.update -= PollSave;
            EditorApplication.update += PollSave;
        }

        private void PollSave()
        {
            if (!saveQueued) return;
            if (EditorApplication.timeSinceStartup < saveDeadline) return;
            SaveState();
        }

        private void SaveState()
        {
            saveQueued = false;
            EditorApplication.update -= PollSave;
            if (state == null) return;
            state.profile = profile;
            state.page = (int)currentPage;
            state.sidebarCollapsed = sidebarCollapsed || (shell != null && shell.Sidebar.UserCollapsed);
            state.SetAvatar(targetAvatar);
            state.SaveNow();
        }

        private void OpenLanguageMenu()
        {
            if (languageButton == null) return;
            var menu = new GenericMenu();
            for (int i = 0; i < ShikiLanguage.Settings.Length; i++)
            {
                int index = i;
                string label = ShikiLanguage.Name(i) + " (" + ShikiLanguage.LanguageCode(i) + ")";
                menu.AddItem(new GUIContent(label), i == AdoLocalizer.SelectedIndex,
                    () => SelectLanguage(index));
            }
            menu.DropDown(languageButton.worldBound);
        }

        private void SelectLanguage(int index)
        {
            if (index < 0 || index >= ShikiLanguage.Settings.Length) return;
            AdoLocalizer.Setting = ShikiLanguage.Settings[index];
            sidebarCollapsed = shell != null ? shell.Sidebar.UserCollapsed : sidebarCollapsed;
            observedLanguage = AdoLocalizer.Setting;
            QueueStateSave();
            BuildUi();
            languageButton?.Focus();
        }

        private static void CycleTheme() => ShikiSettings.Theme = ShikiSettings.Theme switch
        {
            ShikiTheme.Auto => ShikiTheme.Dark,
            ShikiTheme.Dark => ShikiTheme.Light,
            _ => ShikiTheme.Auto
        };

        private void OpenHelpMenu(VisualElement opener)
        {
            var menu = new GenericMenu();
            menu.AddItem(new GUIContent(T("open_package_folder")), false,
                () => EditorUtility.RevealInFinder(PackageFolder));
            menu.AddItem(new GUIContent(T("help")), false,
                () => EditorUtility.DisplayDialog(T("help"), T("help_content"), "OK"));
            menu.DropDown(opener.worldBound);
        }

        private void DisposePreview()
        {
            polygonPreview?.Dispose();
            polygonPreview = null;
            previewPanel?.Dispose();
            previewPanel = null;
        }

        private string MetricLabel(AdoMetricKind kind) => kind switch
        {
            AdoMetricKind.Triangles => T("triangles"),
            AdoMetricKind.SkinnedMeshes => T("skinned_meshes"),
            AdoMetricKind.MaterialSlots => T("material_slots"),
            AdoMetricKind.Bones => T("bones"),
            AdoMetricKind.PhysBones => T("physbones"),
            AdoMetricKind.AffectedTransforms => T("affected_transforms"),
            AdoMetricKind.TextureMemoryMB => T("texture_memory"),
            _ => kind.ToString()
        };

        private string MetricLabel(string metric)
        {
            if (Enum.TryParse(metric, out AdoMetricKind kind)) return MetricLabel(kind);
            return metric;
        }

        private string SeverityLabel(OptimizationSeverity severity) => severity switch
        {
            OptimizationSeverity.Error => T("severity_error"),
            OptimizationSeverity.Warning => T("severity_warning"),
            _ => T("severity_info")
        };

        private void Heading(VisualElement parent, string title, string description = null)
        {
            var heading = new VisualElement();
            heading.AddToClassList("ado-heading");
            heading.Add(new Label(title) { name = "ado-heading-title" });
            heading[0].AddToClassList("ado-title");
            if (!string.IsNullOrEmpty(description))
            {
                var detail = new Label(description);
                detail.AddToClassList("ado-description");
                heading.Add(detail);
            }
            parent.Add(heading);
        }
    }
}
