using System;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    /// <summary>
    /// Phase 4 quality preset for the in-house QEM engine. Fast is the byte-for-byte ENG3
    /// path; Balanced adds skin-weight and blend-shape discontinuity penalties; HighQuality
    /// additionally blends representative-pose quadrics into the collapse metric.
    /// </summary>
    public enum DecimationQualityMode
    {
        Fast = 0,
        Balanced = 1,
        HighQuality = 2
    }
}

namespace SHIKI.AvatarOptimization.Decimation
{
    /// <summary>
    /// Tunable quality and protection settings for the in-house proportional decimator.
    /// VertexLocks is indexed by the source mesh vertex index; true entries are immovable.
    ///
    /// Cost model (ENG3): all geometric quantities are evaluated in a normalised space where
    /// the source bounds diagonal equals 1, so every weight below is unit-free. The collapse
    /// cost is the double-precision quadric evaluation of the candidate position plus a bounded
    /// attribute penalty proportional to the local triangle area (never a global scale squared).
    /// </summary>
    public sealed class DecimationOptions
    {
        public bool[] VertexLocks;
        /// <summary>
        /// Optional per-vertex soft importance multipliers (&gt;= 1). Scales the vertex quadric and
        /// collapse cost so high-importance regions (face, eyes, expressions) are preserved first
        /// and only gently simplified when aggressive triangle budgets mathematically require it.
        /// </summary>
        public float[] VertexImportanceWeights;
        public bool LockBoundaryVertices;
        public bool LockBoneBorders;
        public bool EnableSmartLink = true;
        /// <summary>
        /// Enforces position-equivalence seam synchronization: prevents interior collapses from
        /// pulling seam vertices away from coincident twins, synchronizes paired seam collapses
        /// with identical (position, t), and rejects unmatched/junction seam tears.
        /// </summary>
        public bool SeamSafeCollapse = true;
        /// <summary>
        /// Interpolates UV0-UV7 independently via 3D barycentric coordinates on the best incident
        /// triangle when the optimal placement lies off the collapsed edge, while keeping normals
        /// and tangents linearly interpolated to avoid shading distortion.
        /// </summary>
        public bool UseBarycentricUvInterpolation = true;
        /// <summary>
        /// Rejects edge collapses that would invert the 2D UV0 signed area of any surviving
        /// incident triangle (prevents UV foldover and texture tearing).
        /// </summary>
        public bool PreventUvFoldover = true;
        /// <summary>
        /// Unit-free weight for UV-to-3D density / stretch distortion penalty (Hoppe 1999 /
        /// Garland-Heckbert 1998 attribute-preserving QEM).
        /// </summary>
        public float UvStretchWeight = 0.08f;
        /// <summary>
        /// When enabled and the heap exhausts above TargetTriangles, progressively relaxes
        /// normal-dot and sliver thresholds in up to 2 stages while preserving SeamSafeCollapse
        /// and degenerate-face rejection, enabling deep targets (e.g. Android 15k/20k).
        /// </summary>
        public bool AllowAdaptiveRelaxation;
        public int MaxBoneInfluences = 4;

        /// <summary>Phase 4 quality preset. Fast keeps the existing ENG3 path unchanged.</summary>
        public DecimationQualityMode QualityMode = DecimationQualityMode.Fast;

        /// <summary>Unit-free weight of the per-edge skin-weight L1 discontinuity penalty (Balanced+).</summary>
        public float SkinWeightErrorWeight = 0.05f;

        /// <summary>Unit-free weight of the per-edge blend-shape delta L2 penalty (Balanced+).</summary>
        public float BlendShapeErrorWeight = 0.08f;

        /// <summary>Weight of representative-pose quadrics blended into the metric (HighQuality only).</summary>
        public float PoseAwareWeight = 0.05f;

        // Internal-only diagnostics controls. They are not part of serialized/public option schema.
        internal const int MaxCollapseTraceEvents = 65536;
        internal bool CaptureCollapseTrace { get; set; }
        internal int CollapseTraceEventLimit { get; set; } = MaxCollapseTraceEvents;

        /// <summary>Minimum dominant-bone weight for an edge to count as a bone border.</summary>
        public float BoneBorderMinDominantWeight = 0.35f;

        /// <summary>
        /// Multiplier for the tangent-plane penalty added to boundary-edge endpoints.
        /// The penalty weight of each boundary edge is BoundaryPlaneWeight * this value *
        /// (edge length in normalised space)^2, comparable to the local face quadrics.
        /// </summary>
        public float BoundaryPenalty = 4f;

        /// <summary>Additional multiplier on top of BoundaryPenalty for the boundary tangent-plane quadrics.</summary>
        public float BoundaryPlaneWeight = 1f;

        /// <summary>
        /// Weight of the per-vertex tangent-plane quadric (kept for backwards compatibility;
        /// it is now a unit-free multiplier of the incident face area, not a global scale squared).
        /// </summary>
        public float NormalWeight = 0.02f;

        /// <summary>
        /// Extra weight of the curvature-aware plane pair (the vertex tangent plane plus a copy
        /// offset along the vertex normal). 0 disables. Bounds drift off curved surfaces.
        /// </summary>
        public float CurvatureWeight = 0.1f;

        /// <summary>Unit-free bounded weight for UV discontinuity penalties.</summary>
        public float UvWeight = 0.02f;

        /// <summary>Unit-free bounded weight for vertex-color discontinuity penalties.</summary>
        public float ColorWeight = 0.002f;

        /// <summary>
        /// A collapse is rejected as a flip when a surviving triangle's normal would dot the
        /// pre-collapse normal below this value. -1 effectively disables the angle test while
        /// still rejecting inverted and degenerate triangles.
        /// </summary>
        public float MinimumNormalDot = 0.05f;

        public float MinimumTriangleQuality = 0.001f;

        /// <summary>Position tolerance (source units) for welding coincident seam vertices.</summary>
        public float SmartLinkPositionTolerance = 1e-4f;
        public float SmartLinkNormalTolerance = 0.01f;
        public float SmartLinkUvTolerance = 1e-4f;
        public float SmartLinkColorTolerance = 1e-4f;

        /// <summary>
        /// Normal/tangent delta tolerance used when welding coincident seam vertices. Real
        /// split-seam duplicates are not bit-identical after import, so this is looser than
        /// SmartLinkNormalTolerance; values &lt;= 0 fall back to SmartLinkNormalTolerance.
        /// </summary>
        public float WeldNormalTolerance = 0.05f;

        /// <summary>UV delta tolerance used when welding coincident seam vertices; &lt;= 0 falls back to SmartLinkUvTolerance.</summary>
        public float WeldUvTolerance = 0.05f;

        /// <summary>
        /// When a boundary edge's seam counterpart cannot be welded (attributes differ), the two
        /// sides are collapsed together as one paired candidate so the seam stays matched.
        /// This is the search radius, in quantisation cells (cell = SmartLinkPositionTolerance),
        /// around each seam endpoint. 0 disables pairing (counterparts may then split).
        /// </summary>
        public int SeamPairSearchCells = 2;

        /// <summary>
        /// A collapsed edge's candidate is re-queued and re-evaluated with the next-best
        /// placement when it is rejected (flip/sliver/remaining-triangle fit). This bounds the
        /// number of re-tries per edge; 0 drops rejected edges until a neighbouring collapse
        /// touches them (Meshia-style).
        /// </summary>
        public int MaxCollapseRetries = 16;
    }

    public readonly struct DecimationProgress
    {
        public readonly int SourceTriangles;
        public readonly int TargetTriangles;
        /// <summary>Currently surviving triangles (faces reduced by two per interior collapse).</summary>
        public readonly int CurrentTriangles;
        public readonly int Collapses;
        /// <summary>Currently surviving active vertices.</summary>
        public readonly int ActiveVertices;

        public DecimationProgress(int sourceTriangles, int targetTriangles, int currentTriangles, int collapses)
            : this(sourceTriangles, targetTriangles, currentTriangles, collapses, 0)
        {
        }

        public DecimationProgress(int sourceTriangles, int targetTriangles, int currentTriangles,
            int collapses, int activeVertices)
        {
            SourceTriangles = sourceTriangles;
            TargetTriangles = targetTriangles;
            CurrentTriangles = currentTriangles;
            Collapses = collapses;
            ActiveVertices = activeVertices;
        }
    }

    /// <summary>
    /// Per-run instrumentation counters used by the acceptance harness and tests. Rejected*
    /// counters include both candidates rejected during placement and candidates rejected when
    /// popped after their local topology changed. Heap counters describe actual heap operations.
    /// </summary>
    public sealed class DecimationDiagnostics
    {
        public int VertexMerges { get; internal set; }
        public int Welds { get; internal set; }
        public int PausedMerges { get; internal set; }
        public int ResumedVertices { get; internal set; }
        public int RejectedStale { get; internal set; }
        public int RejectedLocked { get; internal set; }
        public int RejectedFlip { get; internal set; }
        public int RejectedNormalDot { get; internal set; }
        public int RejectedSliver { get; internal set; }
        public int RejectedUvFoldover { get; internal set; }
        public int RejectedInvalidPlacement { get; internal set; }
        public int RejectedNoPlacement { get; internal set; }
        public int RejectedPairedPlacement { get; internal set; }
        public int DeferredOverRemaining { get; internal set; }
        public int OvershootMerges { get; internal set; }
        public int HeapPushes { get; internal set; }
        public int HeapPops { get; internal set; }
        public int HeapStalePops { get; internal set; }
        public int HeapRebuilds { get; internal set; }
        public int HeapEntriesPeak { get; internal set; }
        public int WeldPairsCreated { get; internal set; }
        public int PairedCandidatesCreated { get; internal set; }
        public int InitialVertices { get; internal set; }
        public int InitialTriangles { get; internal set; }
        public int FinalVertices { get; internal set; }
        public int FinalTriangles { get; internal set; }
        public int AcceptedCollapseCostSamples { get; internal set; }
        public double MeanAcceptedQemCost { get; internal set; }
        public double P95AcceptedQemCost { get; internal set; }
        public double MaximumAcceptedQemCost { get; internal set; }
        internal DecimationCollapseTrace CollapseTrace { get; set; }

        internal void CopyFrom(in ReductionCounters source)
        {
            VertexMerges = source.VertexMerges;
            Welds = source.Welds;
            PausedMerges = source.PausedMerges;
            ResumedVertices = source.ResumedVertices;
            RejectedStale = source.RejectedStale;
            RejectedLocked = source.RejectedLocked;
            RejectedFlip = source.RejectedFlip;
            RejectedNormalDot = source.RejectedNormalDot;
            RejectedSliver = source.RejectedSliver;
            RejectedUvFoldover = source.RejectedUvFoldover;
            RejectedInvalidPlacement = source.RejectedInvalidPlacement;
            RejectedNoPlacement = source.RejectedNoPlacement;
            RejectedPairedPlacement = source.RejectedPairedPlacement;
            DeferredOverRemaining = source.DeferredOverRemaining;
            HeapPushes = source.HeapPushes;
            HeapPops = source.HeapPops;
            HeapEntriesPeak = source.HeapEntriesPeak;
            HeapStalePops = source.HeapStalePops;
            HeapRebuilds = source.HeapRebuilds;
            WeldPairsCreated = source.WeldPairsCreated;
            PairedCandidatesCreated = source.PairedCandidatesCreated;
            AcceptedCollapseCostSamples = source.AcceptedCollapseCostCount;
            MeanAcceptedQemCost = source.AcceptedCollapseCostCount > 0
                ? source.AcceptedCollapseCostTotal / source.AcceptedCollapseCostCount : 0.0;
            MaximumAcceptedQemCost = source.AcceptedCollapseCostMax;
        }
    }

    internal enum DecimationCollapseTraceEventKind : byte
    {
        Merge,
        WeldMerge,
        PairedCandidateMerge,
        PairedCandidateWeldMerge,
        VertexResumed
    }

    /// <summary>
    /// One observed committed operation. For merge events VertexA is the keeper and VertexB is
    /// the removed input ID; a PairedCandidate kind means the merge came from a candidate that
    /// had a seam partner, not that both sides committed. For VertexResumed, VertexA is the keeper
    /// and VertexB is reactivated. Resume events also identify the flattened source triangle slot
    /// and corner used by the write, with its three current input vertex IDs immediately before
    /// overwrite. The slot retains its source origin, but its corner IDs may reflect prior rewires;
    /// none of these fields define persistent lineage or morph correspondence.
    /// </summary>
    internal readonly struct DecimationCollapseTraceEvent
    {
        internal readonly DecimationCollapseTraceEventKind Kind;
        internal readonly int VertexA;
        internal readonly int VertexB;
        internal readonly int TriangleId;
        internal readonly int TriangleCorner;
        internal readonly int TriangleVertexA;
        internal readonly int TriangleVertexB;
        internal readonly int TriangleVertexC;

        internal bool HasTriangleContext => TriangleId >= 0 && TriangleCorner >= 0 && TriangleCorner < 3;

        internal DecimationCollapseTraceEvent(DecimationCollapseTraceEventKind kind, int vertexA, int vertexB)
            : this(kind, vertexA, vertexB, -1, -1, -1, -1, -1)
        {
        }

        internal DecimationCollapseTraceEvent(DecimationCollapseTraceEventKind kind, int vertexA, int vertexB,
            int triangleId, int triangleCorner, int triangleVertexA, int triangleVertexB, int triangleVertexC)
        {
            Kind = kind;
            VertexA = vertexA;
            VertexB = vertexB;
            TriangleId = triangleId;
            TriangleCorner = triangleCorner;
            TriangleVertexA = triangleVertexA;
            TriangleVertexB = triangleVertexB;
            TriangleVertexC = triangleVertexC;
        }
    }

    /// <summary>
    /// Opt-in event trace plus the final input-ID to compact-output-ID map. The map is only the
    /// final active vertex remap; events may include welds, paired seam collapses, or resumptions.
    /// It is not a source-to-output deformation correspondence.
    /// </summary>
    internal sealed class DecimationCollapseTrace
    {
        internal DecimationCollapseTrace(DecimationCollapseTraceEvent[] events,
            int[] inputVertexToOutputVertex, int droppedEventCount,
            bool containsWeld, bool containsPairedMerge, bool containsResume)
        {
            Events = events ?? Array.Empty<DecimationCollapseTraceEvent>();
            InputVertexToOutputVertex = inputVertexToOutputVertex ?? Array.Empty<int>();
            DroppedEventCount = droppedEventCount;
            ContainsWeld = containsWeld;
            ContainsPairedCandidate = containsPairedMerge;
            ContainsResume = containsResume;
        }

        internal DecimationCollapseTraceEvent[] Events { get; }
        internal int[] InputVertexToOutputVertex { get; }
        internal int DroppedEventCount { get; }
        internal bool Truncated => DroppedEventCount > 0;
        internal bool ContainsWeld { get; }
        internal bool ContainsPairedCandidate { get; }
        internal bool ContainsResume { get; }
    }

    /// <summary>Owns the newly-created output mesh. The input mesh is never changed.</summary>
    public sealed class DecimationResult
    {
        public Mesh Mesh { get; }
        public int SourceTriangleCount { get; }
        public int TargetTriangleCount { get; }
        public int AchievedTriangleCount { get; }
        public int CollapsedEdges { get; }
        public int RejectedFlips { get; }
        public int RejectedSlivers { get; }
        public DecimationDiagnostics Diagnostics { get; }
        public bool TargetReached => AchievedTriangleCount == TargetTriangleCount;

        internal DecimationResult(Mesh mesh, int sourceTriangleCount, int targetTriangleCount,
            int achievedTriangleCount, int collapsedEdges, int rejectedFlips, int rejectedSlivers,
            DecimationDiagnostics diagnostics)
        {
            Mesh = mesh;
            SourceTriangleCount = sourceTriangleCount;
            TargetTriangleCount = targetTriangleCount;
            AchievedTriangleCount = achievedTriangleCount;
            CollapsedEdges = collapsedEdges;
            RejectedFlips = rejectedFlips;
            RejectedSlivers = rejectedSlivers;
            Diagnostics = diagnostics;
        }
    }

    internal static class DecimationValidation
    {
        internal static void Validate(DecimationOptions options, int vertexCount)
        {
            if (options.VertexLocks != null && options.VertexLocks.Length != vertexCount)
                throw new ArgumentException("VertexLocks must contain one value per source vertex.", nameof(options));
            if (options.MaxBoneInfluences < 1 || options.MaxBoneInfluences > 255)
                throw new ArgumentOutOfRangeException(nameof(options.MaxBoneInfluences));
            if (!IsFiniteNonNegative(options.BoundaryPenalty) ||
                !IsFiniteNonNegative(options.BoundaryPlaneWeight) ||
                !IsFiniteNonNegative(options.NormalWeight) ||
                !IsFiniteNonNegative(options.CurvatureWeight) ||
                !IsFiniteNonNegative(options.UvWeight) ||
                !IsFiniteNonNegative(options.ColorWeight) ||
                !IsFiniteNonNegative(options.SkinWeightErrorWeight) ||
                !IsFiniteNonNegative(options.BlendShapeErrorWeight) ||
                !IsFiniteNonNegative(options.PoseAwareWeight) ||
                !IsFiniteNonNegative(options.MinimumTriangleQuality))
                throw new ArgumentOutOfRangeException(nameof(options), "Weights and quality thresholds must be finite and non-negative.");
            if (options.MinimumNormalDot < -1f || options.MinimumNormalDot > 1f ||
                float.IsNaN(options.MinimumNormalDot))
                throw new ArgumentOutOfRangeException(nameof(options.MinimumNormalDot));
            if (!IsFiniteNonNegative(options.SmartLinkPositionTolerance) ||
                !IsFiniteNonNegative(options.SmartLinkNormalTolerance) ||
                !IsFiniteNonNegative(options.SmartLinkUvTolerance) ||
                !IsFiniteNonNegative(options.SmartLinkColorTolerance) ||
                !IsFiniteNonNegative(options.WeldNormalTolerance) ||
                !IsFiniteNonNegative(options.WeldUvTolerance) ||
                !IsFiniteNonNegative(options.BoneBorderMinDominantWeight))
                throw new ArgumentOutOfRangeException(nameof(options), "Link and bone-border tolerances must be finite and non-negative.");
            if (options.SeamPairSearchCells < 0)
                throw new ArgumentOutOfRangeException(nameof(options.SeamPairSearchCells));
            if (options.MaxCollapseRetries < 0)
                throw new ArgumentOutOfRangeException(nameof(options.MaxCollapseRetries));
        }

        private static bool IsFiniteNonNegative(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value) && value >= 0f;
    }
}
