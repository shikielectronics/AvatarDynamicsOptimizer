using System;
using System.Collections.Generic;
using System.Threading;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace SHIKI.AvatarOptimization.Decimation
{
    /// <summary>
    /// In-house edge-collapse engine (Garland-Heckbert position QEM, Hoppe-style attribute costs).
    /// The source mesh is read-only and every call creates a new Mesh.
    ///
    /// ENG3 rewrite: the collapse loop runs as one Burst job over flat native arrays. Positions
    /// and quadrics live in a normalised space (bounds diagonal == 1) and the quadrics are
    /// double precision, so optimal placements are scale-free and well conditioned; the 3D
    /// optimum falls back to an interior point on the edge (never silently onto an endpoint,
    /// which caused the old degenerate-collapse stall). Boundary penalties are proportional to
    /// edge length squared against face-area quadric weights. Split seams are welded when the
    /// attributes match and collapsed as paired seam edges (both sides together) when they do
    /// not, and rejected candidates are re-queued with the next-best placement, so meshes reach
    /// the exact target whenever locks allow.
    /// </summary>
    public readonly struct DecimationBatchRequest
    {
        public readonly Mesh Source;
        public readonly SkinnedMeshRenderer SkinnedRenderer;
        public readonly int TargetTriangleCount;
        public readonly DecimationOptions Options;

        public DecimationBatchRequest(Mesh source, SkinnedMeshRenderer skinnedRenderer,
            int targetTriangleCount, DecimationOptions options = null)
        {
            Source = source;
            SkinnedRenderer = skinnedRenderer;
            TargetTriangleCount = targetTriangleCount;
            Options = options;
        }
    }

    public static partial class DecimationEngine
    {
        public const string AlgorithmCitation = "Garland and Heckbert, 1997, Surface Simplification Using Quadric Error Metrics; Hoppe, 1999, New Quadric Metric for Simplifying Meshes with Appearance Attributes.";

        private const int ChunkCollapses = 8192;

        public static DecimationResult Decimate(Mesh source, SkinnedMeshRenderer skinnedRenderer,
            int targetTriangleCount, DecimationOptions options = null,
            CancellationToken cancellationToken = default(CancellationToken),
            Action<DecimationProgress> progress = null)
        {
            if (!source) throw new ArgumentNullException(nameof(source));
            if (targetTriangleCount < 0) throw new ArgumentOutOfRangeException(nameof(targetTriangleCount));
            if (!source.isReadable) throw new InvalidOperationException("The source mesh must have Read/Write enabled.");
            options = options ?? new DecimationOptions();
            DecimationValidation.Validate(options, source.vertexCount);
            cancellationToken.ThrowIfCancellationRequested();

            int sourceVertexCount = source.vertexCount;
            int sourceTriangles = CountTriangles(source);
            int target = Math.Min(targetTriangleCount, sourceTriangles);
            progress?.Invoke(new DecimationProgress(sourceTriangles, target, sourceTriangles, 0, sourceVertexCount));
            cancellationToken.ThrowIfCancellationRequested();

            var context = new ReductionContext();
            var read = new MeshReadData();
            Mesh output = null;
            NativeArray<DecimationCollapseTraceEvent> traceEvents = default(NativeArray<DecimationCollapseTraceEvent>);
            NativeArray<int> traceState = default(NativeArray<int>);
            bool captureTrace = options.CaptureCollapseTrace;
            bool outputTransferred = false;
            try
            {
                if (captureTrace && target < sourceTriangles && sourceVertexCount > 1)
                {
                    int eventLimit = Math.Max(1, Math.Min(DecimationOptions.MaxCollapseTraceEvents,
                        options.CollapseTraceEventLimit));
                    traceEvents = new NativeArray<DecimationCollapseTraceEvent>(eventLimit,
                        Allocator.TempJob, NativeArrayOptions.UninitializedMemory);
                    traceState = new NativeArray<int>(3, Allocator.TempJob, NativeArrayOptions.ClearMemory);
                }

                bool reduced = false;
                if (sourceTriangles > 0 && sourceVertexCount > 0)
                {
                    ReadInto(source, skinnedRenderer, options, ref context, cancellationToken,
                        sourceTriangles, sourceVertexCount, target, read, Allocator.TempJob);
                    if (target < sourceTriangles && sourceVertexCount > 1)
                        RunChunks(ref context, target, sourceTriangles, cancellationToken, progress,
                            traceEvents, traceState);
                    reduced = true;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (reduced)
                    progress?.Invoke(new DecimationProgress(sourceTriangles, target, context.TriCount,
                        context.Counters.VertexMerges, context.ActiveVertexCount));
                cancellationToken.ThrowIfCancellationRequested();
                var diagnostics = new DecimationDiagnostics();
                int[] inputVertexToOutputVertex = null;
                output = reduced
                    ? BuildOutput(source, ref context, sourceVertexCount, read,
                        captureTrace, out inputVertexToOutputVertex)
                    : BuildCopy(source, sourceVertexCount);
                if (captureTrace && inputVertexToOutputVertex == null)
                {
                    inputVertexToOutputVertex = new int[sourceVertexCount];
                    for (int vertex = 0; vertex < sourceVertexCount; vertex++)
                        inputVertexToOutputVertex[vertex] = vertex;
                }
                if (reduced)
                {
                    diagnostics.CopyFrom(context.Counters);
                    diagnostics.InitialVertices = sourceVertexCount;
                    diagnostics.InitialTriangles = sourceTriangles;
                    diagnostics.FinalVertices = context.ActiveVertexCount;
                    diagnostics.FinalTriangles = context.TriCount;
                    diagnostics.HeapEntriesPeak = context.Counters.HeapEntriesPeak;
                    CopyAcceptedCollapseCostStats(ref context, diagnostics);
                }
                else
                {
                    diagnostics.InitialVertices = sourceVertexCount;
                    diagnostics.InitialTriangles = sourceTriangles;
                    diagnostics.FinalVertices = sourceVertexCount;
                    diagnostics.FinalTriangles = sourceTriangles;
                }
                if (captureTrace)
                    diagnostics.CollapseTrace = CopyCollapseTrace(traceEvents, traceState,
                        inputVertexToOutputVertex);
                int achieved = reduced ? context.TriCount : sourceTriangles;
                int collapses = reduced ? context.Counters.VertexMerges : 0;
                int flips = reduced ? context.Counters.RejectedFlip + context.Counters.RejectedNormalDot : 0;
                int slivers = reduced ? context.Counters.RejectedSliver : 0;
                var result = new DecimationResult(output, sourceTriangles, target, achieved, collapses,
                    flips, slivers, diagnostics);
                outputTransferred = true;
                return result;
            }
            finally
            {
                if (!outputTransferred && output) UnityEngine.Object.DestroyImmediate(output);
                if (traceEvents.IsCreated) traceEvents.Dispose();
                if (traceState.IsCreated) traceState.Dispose();
                context.Dispose();
            }
        }

        public static DecimationResult[] DecimateBatch(IReadOnlyList<DecimationBatchRequest> requests,
            CancellationToken cancellationToken = default(CancellationToken),
            Action<int, int> progress = null)
        {
            if (requests == null) throw new ArgumentNullException(nameof(requests));
            int count = requests.Count;
            var results = new DecimationResult[count];
            if (count == 0) return results;

            var contexts = new ReductionContext[count];
            var reads = new MeshReadData[count];
            var scalarsArr = new NativeArray<ContextScalars>[count];
            var sourceTris = new int[count];
            var targets = new int[count];
            var reducedFlags = new bool[count];
            var activeFlags = new bool[count];
            var outputs = new Mesh[count];
            bool outputsTransferred = false;

            try
            {
                // Phase 1: Main-thread mesh read & native setup
                for (int i = 0; i < count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var req = requests[i];
                    if (!req.Source) throw new ArgumentNullException(nameof(req.Source));
                    if (req.TargetTriangleCount < 0) throw new ArgumentOutOfRangeException(nameof(req.TargetTriangleCount));
                    if (!req.Source.isReadable) throw new InvalidOperationException("The source mesh must have Read/Write enabled.");
                    var opts = req.Options ?? new DecimationOptions();
                    DecimationValidation.Validate(opts, req.Source.vertexCount);

                    int vc = req.Source.vertexCount;
                    int st = CountTriangles(req.Source);
                    int tgt = Math.Min(req.TargetTriangleCount, st);
                    sourceTris[i] = st;
                    targets[i] = tgt;
                    reads[i] = new MeshReadData();

                    if (st > 0 && vc > 0)
                    {
                        ReadInto(req.Source, req.SkinnedRenderer, opts, ref contexts[i], cancellationToken,
                            st, vc, tgt, reads[i], Allocator.TempJob);
                        reducedFlags[i] = true;
                        if (tgt < st && vc > 1)
                        {
                            var scalars = new NativeArray<ContextScalars>(1, Allocator.TempJob);
                            scalars[0] = new ContextScalars
                            {
                                TriCount = contexts[i].TriCount,
                                ActiveVertexCount = contexts[i].ActiveVertexCount,
                                NextSeq = contexts[i].NextSeq,
                                SetupDone = contexts[i].SetupDone ? 1 : 0,
                                LastRemainingWithDeferred = contexts[i].LastRemainingWithDeferred,
                                HeapCompactThreshold = contexts[i].HeapCompactThreshold,
                                Stalled = 0,
                                RelaxationStage = 0,
                                MinNormalDot = contexts[i].P.MinNormalDot,
                                MinQuality = contexts[i].P.MinQuality,
                                Counters = contexts[i].Counters
                            };
                            scalarsArr[i] = scalars;
                            activeFlags[i] = true;
                        }
                    }
                }

                // Phase 2: Parallel Burst job waves across all active meshes
                int completedCount = 0;
                for (int i = 0; i < count; i++)
                    if (!activeFlags[i]) completedCount++;
                progress?.Invoke(completedCount, count);

                var handles = new List<JobHandle>(count);
                var activeIndices = new List<int>(count);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    handles.Clear();
                    activeIndices.Clear();
                    for (int i = 0; i < count; i++)
                    {
                        if (!activeFlags[i]) continue;
                        ContextScalars s = scalarsArr[i][0];
                        s.CollapseBudget = ChunkCollapses;
                        s.MaxPops = ChunkCollapses * 12 + 4096;
                        s.PopsDone = 0;
                        s.CollapsesDone = 0;
                        scalarsArr[i][0] = s;
                        var job = new ReductionJob { Context = contexts[i], Scalars = scalarsArr[i] };
                        handles.Add(job.Schedule());
                        activeIndices.Add(i);
                    }
                    if (handles.Count == 0) break;

                    var nativeHandles = new NativeArray<JobHandle>(handles.Count, Allocator.Temp);
                    try
                    {
                        for (int k = 0; k < handles.Count; k++) nativeHandles[k] = handles[k];
                        JobHandle.CompleteAll(nativeHandles);
                    }
                    finally
                    {
                        nativeHandles.Dispose();
                    }

                    bool anyCompletedThisWave = false;
                    for (int k = 0; k < activeIndices.Count; k++)
                    {
                        int idx = activeIndices[k];
                        ContextScalars s = scalarsArr[idx][0];
                        contexts[idx].TriCount = s.TriCount;
                        contexts[idx].ActiveVertexCount = s.ActiveVertexCount;
                        contexts[idx].NextSeq = s.NextSeq;
                        contexts[idx].SetupDone = s.SetupDone != 0;
                        contexts[idx].LastRemainingWithDeferred = s.LastRemainingWithDeferred;
                        contexts[idx].HeapCompactThreshold = s.HeapCompactThreshold;
                        contexts[idx].Counters = s.Counters;
                        if (contexts[idx].TriCount <= targets[idx] || s.Stalled != 0)
                        {
                            activeFlags[idx] = false;
                            completedCount++;
                            anyCompletedThisWave = true;
                        }
                    }
                    if (anyCompletedThisWave)
                        progress?.Invoke(completedCount, count);
                }

                // Phase 3: Main-thread output mesh construction
                for (int i = 0; i < count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var req = requests[i];
                    int vc = req.Source.vertexCount;
                    int st = sourceTris[i];
                    int tgt = targets[i];
                    bool reduced = reducedFlags[i];

                    outputs[i] = reduced
                        ? BuildOutput(req.Source, ref contexts[i], vc, reads[i], false, out _)
                        : BuildCopy(req.Source, vc);

                    var diagnostics = new DecimationDiagnostics();
                    if (reduced)
                    {
                        diagnostics.CopyFrom(contexts[i].Counters);
                        diagnostics.InitialVertices = vc;
                        diagnostics.InitialTriangles = st;
                        diagnostics.FinalVertices = contexts[i].ActiveVertexCount;
                        diagnostics.FinalTriangles = contexts[i].TriCount;
                        diagnostics.HeapEntriesPeak = contexts[i].Counters.HeapEntriesPeak;
                        CopyAcceptedCollapseCostStats(ref contexts[i], diagnostics);
                    }
                    else
                    {
                        diagnostics.InitialVertices = vc;
                        diagnostics.InitialTriangles = st;
                        diagnostics.FinalVertices = vc;
                        diagnostics.FinalTriangles = st;
                    }

                    int achieved = reduced ? contexts[i].TriCount : st;
                    int collapses = reduced ? contexts[i].Counters.VertexMerges : 0;
                    int flips = reduced ? contexts[i].Counters.RejectedFlip + contexts[i].Counters.RejectedNormalDot : 0;
                    int slivers = reduced ? contexts[i].Counters.RejectedSliver : 0;
                    results[i] = new DecimationResult(outputs[i], st, tgt, achieved, collapses, flips, slivers, diagnostics);
                }
                outputsTransferred = true;
                return results;
            }
            finally
            {
                if (!outputsTransferred)
                {
                    for (int i = 0; i < count; i++)
                        if (outputs[i]) UnityEngine.Object.DestroyImmediate(outputs[i]);
                }
                for (int i = 0; i < count; i++)
                {
                    if (scalarsArr[i].IsCreated) scalarsArr[i].Dispose();
                    contexts[i].Dispose();
                }
            }
        }

        private static DecimationCollapseTrace CopyCollapseTrace(
            NativeArray<DecimationCollapseTraceEvent> traceEvents, NativeArray<int> traceState,
            int[] inputVertexToOutputVertex)
        {
            if (!traceEvents.IsCreated || !traceState.IsCreated)
                return new DecimationCollapseTrace(Array.Empty<DecimationCollapseTraceEvent>(),
                    inputVertexToOutputVertex, 0, false, false, false);

            int stored = Math.Max(0, Math.Min(traceState[0], traceEvents.Length));
            var events = new DecimationCollapseTraceEvent[stored];
            for (int index = 0; index < stored; index++) events[index] = traceEvents[index];
            int flags = traceState[2];
            return new DecimationCollapseTrace(events, inputVertexToOutputVertex,
                Math.Max(0, traceState[1]),
                (flags & DecimationCollapseTraceWriter.ContainsWeldFlag) != 0,
                (flags & DecimationCollapseTraceWriter.ContainsPairedFlag) != 0,
                (flags & DecimationCollapseTraceWriter.ContainsResumeFlag) != 0);
        }

        private static int CountTriangles(Mesh source)
        {
            int total = 0;
            for (int s = 0; s < source.subMeshCount; s++)
            {
                if (source.GetTopology(s) != MeshTopology.Triangles)
                    throw new NotSupportedException("The decimation engine accepts triangle submeshes only.");
                total += (int)(source.GetIndexCount(s) / 3);
            }
            return total;
        }

        private static void CopyAcceptedCollapseCostStats(ref ReductionContext context,
            DecimationDiagnostics diagnostics)
        {
            int count = Math.Min(context.Counters.AcceptedCollapseCostCount,
                context.CollapseCosts.IsCreated ? context.CollapseCosts.Length : 0);
            if (count <= 0) return;

            var costs = new double[count];
            for (int i = 0; i < count; i++) costs[i] = context.CollapseCosts[i];
            Array.Sort(costs);
            diagnostics.P95AcceptedQemCost = costs[(int)((count - 1) * 0.95)];
        }

        private static void RunChunks(ref ReductionContext context, int target, int sourceTriangles,
            CancellationToken cancellationToken, Action<DecimationProgress> progress,
            NativeArray<DecimationCollapseTraceEvent> traceEvents, NativeArray<int> traceState)
        {
            var scalars = new NativeArray<ContextScalars>(1, Allocator.TempJob);
            try
            {
                var initial = new ContextScalars
                {
                    TriCount = context.TriCount,
                    ActiveVertexCount = context.ActiveVertexCount,
                    NextSeq = context.NextSeq,
                    SetupDone = context.SetupDone ? 1 : 0,
                    LastRemainingWithDeferred = context.LastRemainingWithDeferred,
                    HeapCompactThreshold = context.HeapCompactThreshold,
                    Stalled = 0,
                    RelaxationStage = 0,
                    MinNormalDot = context.P.MinNormalDot,
                    MinQuality = context.P.MinQuality,
                    Counters = context.Counters
                };
                scalars[0] = initial;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ContextScalars s = scalars[0];
                    s.CollapseBudget = ChunkCollapses;
                    s.MaxPops = ChunkCollapses * 12 + 4096;
                    s.PopsDone = 0;
                    s.CollapsesDone = 0;
                    scalars[0] = s;
                    try
                    {
                        if (traceEvents.IsCreated && traceState.IsCreated)
                        {
                            var traceJob = new ReductionTraceJob
                            {
                                Context = context,
                                Scalars = scalars,
                                TraceEvents = traceEvents,
                                TraceState = traceState
                            };
                            traceJob.Schedule().Complete();
                        }
                        else
                        {
                            var job = new ReductionJob { Context = context, Scalars = scalars };
                            job.Schedule().Complete();
                        }
                    }
                    catch (Exception e)
                    {
                        throw new InvalidOperationException(
                            "The in-house decimation Burst job failed: " + e.Message, e);
                    }
                    s = scalars[0];
                    context.TriCount = s.TriCount;
                    context.ActiveVertexCount = s.ActiveVertexCount;
                    context.NextSeq = s.NextSeq;
                    context.SetupDone = s.SetupDone != 0;
                    context.LastRemainingWithDeferred = s.LastRemainingWithDeferred;
                    context.HeapCompactThreshold = s.HeapCompactThreshold;
                    context.Counters = s.Counters;
                    progress?.Invoke(new DecimationProgress(sourceTriangles, target, context.TriCount,
                        context.Counters.VertexMerges, context.ActiveVertexCount));
                    cancellationToken.ThrowIfCancellationRequested();
                    if (context.TriCount <= target) break;
                    if (s.Stalled != 0) break;
                }
            }
            finally
            {
                if (scalars.IsCreated) scalars.Dispose();
            }
        }

        // ---------------------------------------------------------------- input

        private sealed class BlendShapeFrameRef
        {
            internal string Name;
            internal float Weight;
            internal int Shape;
            internal int Frame;
        }

        private sealed class MeshReadData
        {
            internal bool HasNormalsSource;
            internal bool HasTangentsSource;
            internal bool HasColorsSource;
            internal List<BlendShapeFrameRef> Frames;
            internal Vector3 Center;
            internal float Diagonal;
        }

        private static void ReadInto(Mesh source, SkinnedMeshRenderer skinnedRenderer,
            DecimationOptions options, ref ReductionContext context, CancellationToken token,
            int sourceTriangles, int vertexCount, int target, MeshReadData read, Allocator allocator,
            bool deferBlendShapeRead = false)
        {
            Vector3[] positions = source.vertices;
            if (positions.Length != vertexCount)
                throw new InvalidOperationException("The source mesh vertex stream is incomplete.");
            Vector3 center = source.bounds.center;
            Vector3 boundsSize = source.bounds.size;
            double diagonalLength = IsFinite(center) && IsFinite(boundsSize)
                ? Math.Sqrt((double)boundsSize.x * boundsSize.x +
                    (double)boundsSize.y * boundsSize.y + (double)boundsSize.z * boundsSize.z)
                : double.NaN;
            if (!IsFinite(diagonalLength) || diagonalLength > float.MaxValue)
                ComputeFiniteBounds(positions, out center, out diagonalLength);
            if (!IsFinite(diagonalLength) || diagonalLength > float.MaxValue)
                throw new InvalidOperationException("The source mesh bounds are not finite.");
            float diagonal = diagonalLength < 1e-6 ? 1f : (float)diagonalLength;
            double invDiagonal = 1.0 / diagonal;

            var submeshIndices = new int[source.subMeshCount][];
            for (int s = 0; s < source.subMeshCount; s++)
            {
                token.ThrowIfCancellationRequested();
                int[] indices = source.GetTriangles(s);
                submeshIndices[s] = indices;
            }
            int triangleCapacity = sourceTriangles;

            context.VertexCount = vertexCount;
            context.TriangleCapacity = triangleCapacity;
            context.TriCount = triangleCapacity;
            context.ActiveVertexCount = vertexCount;
            context.TargetTriangles = target;
            context.LastRemainingWithDeferred = -1;
            context.BlendShapeFrameCount = 0;
            context.NextSeq = 0;
            context.CollapseCosts = new NativeList<double>(Math.Max(1, vertexCount), allocator);
            context.AreaSum = new NativeArray<double>(vertexCount, allocator);
            context.Degree = new NativeArray<int>(vertexCount, allocator);

            context.Position = new NativeArray<double3>(vertexCount, allocator);
            for (int i = 0; i < vertexCount; i++)
            {
                Vector3 p = positions[i];
                context.Position[i] = new double3(((double)p.x - center.x) * invDiagonal,
                    ((double)p.y - center.y) * invDiagonal, ((double)p.z - center.z) * invDiagonal);
            }
            context.Quadric = new NativeArray<double4x4>(vertexCount, allocator);
            context.Head = new NativeArray<int>(vertexCount, allocator);
            for (int i = 0; i < vertexCount; i++) context.Head[i] = -1;
            context.Next = new NativeArray<int>(Math.Max(1, triangleCapacity * 3), allocator, NativeArrayOptions.UninitializedMemory);
            context.Triangle = new NativeArray<int3>(Math.Max(1, triangleCapacity), allocator, NativeArrayOptions.UninitializedMemory);
            context.TriActive = new NativeArray<byte>(Math.Max(1, triangleCapacity), allocator, NativeArrayOptions.ClearMemory);
            context.FaceNormal = new NativeArray<float3>(Math.Max(1, triangleCapacity), allocator, NativeArrayOptions.UninitializedMemory);
            context.Submesh = new NativeArray<int>(Math.Max(1, triangleCapacity), allocator, NativeArrayOptions.UninitializedMemory);
            context.Version = new NativeArray<int>(vertexCount, allocator);
            context.Locked = new NativeArray<int>(vertexCount, allocator);
            context.VertexActive = new NativeArray<byte>(vertexCount, allocator, NativeArrayOptions.ClearMemory);
            context.WasWelded = new NativeArray<byte>(vertexCount, allocator, NativeArrayOptions.ClearMemory);
            for (int i = 0; i < vertexCount; i++) context.VertexActive[i] = 1;
            if (options.VertexLocks != null)
                for (int i = 0; i < vertexCount && i < options.VertexLocks.Length; i++)
                    context.Locked[i] = options.VertexLocks[i] ? 1 : 0;
            if (options.VertexImportanceWeights != null && options.VertexImportanceWeights.Length > 0)
            {
                context.VertexImportance = new NativeArray<float>(vertexCount, allocator);
                for (int i = 0; i < vertexCount; i++)
                {
                    float w = i < options.VertexImportanceWeights.Length ? options.VertexImportanceWeights[i] : 1f;
                    context.VertexImportance[i] = IsFinite(w) && w > 1f ? w : 1f;
                }
                context.HasVertexImportance = true;
            }

            // Triangles: flat int3 + per-corner linked lists.
            int cursor = 0;
            for (int s = 0; s < submeshIndices.Length; s++)
            {
                int[] indices = submeshIndices[s];
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                    if ((uint)a >= (uint)vertexCount || (uint)b >= (uint)vertexCount || (uint)c >= (uint)vertexCount)
                        throw new InvalidOperationException("The source mesh contains an out-of-range triangle index.");
                    context.Triangle[cursor] = new int3(a, b, c);
                    context.TriActive[cursor] = 1;
                    context.Submesh[cursor] = s;
                    AddIncident(context.Head, context.Next, a, cursor * 3);
                    AddIncident(context.Head, context.Next, b, cursor * 3 + 1);
                    AddIncident(context.Head, context.Next, c, cursor * 3 + 2);
                    cursor++;
                }
            }

            Vector3[] sourceNormals = source.normals;
            bool hasNormals = source.HasVertexAttribute(VertexAttribute.Normal) && sourceNormals.Length == vertexCount;
            if (!hasNormals) sourceNormals = CalculateSmoothNormals(positions, submeshIndices);
            context.Normal = new NativeArray<float4>(vertexCount, allocator);
            for (int i = 0; i < vertexCount; i++)
                context.Normal[i] = new float4(sourceNormals[i].x, sourceNormals[i].y, sourceNormals[i].z, hasNormals ? 1f : 0f);
            read.HasNormalsSource = hasNormals;

            Vector4[] sourceTangents = source.tangents;
            bool hasTangents = source.HasVertexAttribute(VertexAttribute.Tangent) && sourceTangents.Length == vertexCount;
            if (hasTangents)
            {
                context.Tangent = new NativeArray<float4>(vertexCount, allocator);
                for (int i = 0; i < vertexCount; i++) context.Tangent[i] = sourceTangents[i];
            }
            context.HasTangents = hasTangents;
            read.HasTangentsSource = hasTangents;

            Color[] sourceColors = source.colors;
            bool hasColors = source.HasVertexAttribute(VertexAttribute.Color) && sourceColors.Length == vertexCount;
            if (hasColors)
            {
                context.Color = new NativeArray<float4>(vertexCount, allocator);
                for (int i = 0; i < vertexCount; i++)
                    context.Color[i] = new float4(sourceColors[i].r, sourceColors[i].g, sourceColors[i].b, sourceColors[i].a);
            }
            context.HasColors = hasColors;
            read.HasColorsSource = hasColors;

            context.UvDimension = new NativeArray<int>(8, allocator);
            ReadUvChannels(source, vertexCount, options, ref context, token, allocator);

            ReadBoneWeights(source, vertexCount, options.MaxBoneInfluences, ref context, allocator);
            if (deferBlendShapeRead)
                PrepareBlendShapes(source, vertexCount, ref context, read, allocator);
            else
                ReadBlendShapes(source, vertexCount, invDiagonal, ref context, token, read, allocator);
            read.Center = center;
            read.Diagonal = diagonal;

            if (options.QualityMode == DecimationQualityMode.HighQuality)
                BuildPoseQuadrics(source, skinnedRenderer, positions, submeshIndices, center,
                    invDiagonal, vertexCount, ref context, allocator);

            context.BoneLimit = skinnedRenderer != null && skinnedRenderer.bones != null
                ? skinnedRenderer.bones.Length : int.MaxValue;
            if (options.LockBoneBorders && context.HasBones)
            {
                context.DominantBone = new NativeArray<int>(vertexCount, allocator);
                context.DominantStrength = new NativeArray<double>(vertexCount, allocator);
                for (int vertex = 0; vertex < vertexCount; vertex++)
                {
                    int bestBone = -1;
                    double bestWeight = 0.0;
                    int baseIndex = vertex * context.BoneStride;
                    for (int i = 0; i < context.BoneCount[vertex]; i++)
                    {
                        double weight = context.BoneWeight[baseIndex + i];
                        if (weight > bestWeight)
                        {
                            bestWeight = weight;
                            bestBone = (int)context.BoneIndex[baseIndex + i];
                        }
                    }
                    context.DominantBone[vertex] = bestBone;
                    context.DominantStrength[vertex] = bestWeight;
                }
            }
            context.P = BuildParams(options, diagonal, invDiagonal);
            context.InitHeap(triangleCapacity + 4096, allocator);
            if (context.P.SmartLinks && context.P.PositionTol > 0.0 && vertexCount > 0)
                context.BuildPositionBuckets(context.P.PositionTol, allocator);
            context.EnsureOptionalJobContainersCreated(allocator);
        }

        private static void AddIncident(NativeArray<int> head, NativeArray<int> next, int vertex, int node)
        {
            next[node] = head[vertex];
            head[vertex] = node;
        }

        private static void ReadUvChannels(Mesh source, int vertexCount, DecimationOptions options,
            ref ReductionContext context, CancellationToken token, Allocator allocator)
        {
            for (int channel = 0; channel < 8; channel++)
            {
                token.ThrowIfCancellationRequested();
                VertexAttribute attribute = (VertexAttribute)((int)VertexAttribute.TexCoord0 + channel);
                if (!source.HasVertexAttribute(attribute)) continue;
                int dimension = source.GetVertexAttributeDimension(attribute);
                if (dimension < 1 || dimension > 4) continue;
                var list = new List<Vector4>(vertexCount);
                source.GetUVs(channel, list);
                var buffer = new NativeArray<float4>(vertexCount, allocator);
                for (int i = 0; i < vertexCount; i++)
                {
                    Vector4 value = i < list.Count ? list[i] : Vector4.zero;
                    buffer[i] = value;
                }
                context.UvDimension[channel] = dimension;
                switch (channel)
                {
                    case 0: context.Uv0 = buffer; break;
                    case 1: context.Uv1 = buffer; break;
                    case 2: context.Uv2 = buffer; break;
                    case 3: context.Uv3 = buffer; break;
                    case 4: context.Uv4 = buffer; break;
                    case 5: context.Uv5 = buffer; break;
                    case 6: context.Uv6 = buffer; break;
                    default: context.Uv7 = buffer; break;
                }
            }
        }

        private const int MaxStoredInfluences = 16;

        private static void ReadBoneWeights(Mesh source, int vertexCount, int maxInfluences,
            ref ReductionContext context, Allocator allocator)
        {
            context.HasBones = false;
            using (NativeArray<byte> nativeCounts = source.GetBonesPerVertex())
            using (NativeArray<BoneWeight1> nativeWeights = source.GetAllBoneWeights())
            {
                if (nativeCounts.Length != vertexCount || nativeWeights.Length == 0) return;
                int observedMax = 0;
                int offset = 0;
                for (int v = 0; v < vertexCount; v++)
                {
                    int c = nativeCounts[v];
                    observedMax = Math.Max(observedMax, c);
                    offset += c;
                }
                if (offset == 0) return;
                if (offset != nativeWeights.Length)
                    throw new InvalidOperationException("The source mesh bone-weight stream is inconsistent.");
                int stride = Math.Min(MaxStoredInfluences, Math.Max(4, observedMax));

                context.BoneCount = new NativeArray<int>(vertexCount, allocator);
                context.BoneIndex = new NativeArray<float>(vertexCount * stride, allocator);
                context.BoneWeight = new NativeArray<float>(vertexCount * stride, allocator);
                context.BoneStride = stride;
                context.HasBones = true;

                // Truncation above the storage stride keeps the largest influences, like merges do.
                var tempIdx = new int[MaxStoredInfluences];
                var tempWt = new float[MaxStoredInfluences];
                offset = 0;
                for (int v = 0; v < vertexCount; v++)
                {
                    int c = nativeCounts[v];
                    int stored = Math.Min(c, stride);
                    for (int i = 0; i < stored; i++)
                    {
                        tempIdx[i] = -1;
                        tempWt[i] = 0f;
                    }
                    for (int i = 0; i < c; i++)
                    {
                        BoneWeight1 w = nativeWeights[offset + i];
                        if (c <= stride)
                        {
                            tempIdx[i] = w.boneIndex;
                            tempWt[i] = w.weight;
                            continue;
                        }
                        InsertTruncatedBoneInfluence(w.boneIndex, w.weight, stored, tempIdx, tempWt);
                    }
                    if (c > stride)
                    {
                        float sum = 0f;
                        for (int k = 0; k < stored; k++) sum += tempWt[k];
                        if (sum > 1e-20f)
                            for (int k = 0; k < stored; k++) tempWt[k] /= sum;
                    }
                    context.BoneCount[v] = stored;
                    int baseIndex = v * stride;
                    for (int k = 0; k < stored; k++)
                    {
                        context.BoneIndex[baseIndex + k] = tempIdx[k];
                        context.BoneWeight[baseIndex + k] = tempWt[k];
                    }
                    offset += c;
                }
                _ = maxInfluences;
            }
        }

        internal static void InsertTruncatedBoneInfluence(int boneIndex, float weight, int stored,
            int[] boneIndices, float[] boneWeights)
        {
            int knownIndex = -1;
            for (int index = 0; index < stored; index++)
                if (boneIndices[index] == boneIndex) { knownIndex = index; break; }
            if (knownIndex >= 0)
            {
                boneWeights[knownIndex] += weight;
                return;
            }

            int place = -1;
            for (int index = 0; index < stored; index++)
            {
                if (boneIndices[index] < 0) { place = index; break; }
                if (place < 0 || boneWeights[index] < boneWeights[place]) place = index;
            }
            if (place >= 0 && (boneIndices[place] < 0 || weight > boneWeights[place]))
            {
                boneIndices[place] = boneIndex;
                boneWeights[place] = weight;
            }
        }

        private static int PrepareBlendShapes(Mesh source, int vertexCount,
            ref ReductionContext context, MeshReadData read, Allocator allocator)
        {
            int shapes = source.blendShapeCount;
            int frameTotal = 0;
            var frameRefs = new List<BlendShapeFrameRef>();
            for (int s = 0; s < shapes; s++)
            {
                int frames = source.GetBlendShapeFrameCount(s);
                for (int f = 0; f < frames; f++)
                    frameRefs.Add(new BlendShapeFrameRef
                    {
                        Name = source.GetBlendShapeName(s),
                        Weight = source.GetBlendShapeFrameWeight(s, f),
                        Shape = s,
                        Frame = f
                    });
                frameTotal += frames;
            }
            read.Frames = frameRefs;
            context.BlendShapeFrameCount = frameTotal;
            if (frameTotal == 0) return 0;
            int total = frameTotal * vertexCount;
            context.DeltaVertices = new NativeList<float3>(allocator);
            context.DeltaNormals = new NativeList<float3>(allocator);
            context.DeltaTangents = new NativeList<float3>(allocator);
            context.DeltaVertices.ResizeUninitialized(total);
            context.DeltaNormals.ResizeUninitialized(total);
            context.DeltaTangents.ResizeUninitialized(total);
            return frameTotal;
        }

        private static void ReadBlendShapeFrame(Mesh source, int vertexCount, double invDiagonal,
            ref ReductionContext context, MeshReadData read, int frame,
            Vector3[] dv, Vector3[] dn, Vector3[] dt)
        {
            BlendShapeFrameRef info = read.Frames[frame];
            Array.Clear(dv, 0, dv.Length);
            Array.Clear(dn, 0, dn.Length);
            Array.Clear(dt, 0, dt.Length);
            source.GetBlendShapeFrameVertices(info.Shape, info.Frame, dv, dn, dt);
            int offset = frame * vertexCount;
            for (int v = 0; v < vertexCount; v++)
            {
                // WriteBlendShapes restores all channels by the mesh diagonal.
                // Normalize each input channel here so only positional scale changes.
                context.DeltaVertices[offset + v] = Scale(dv[v], invDiagonal);
                context.DeltaNormals[offset + v] = Scale(dn[v], invDiagonal);
                context.DeltaTangents[offset + v] = Scale(dt[v], invDiagonal);
            }
        }

        private static void ReadBlendShapes(Mesh source, int vertexCount, double invDiagonal,
            ref ReductionContext context, CancellationToken token, MeshReadData read, Allocator allocator)
        {
            int frameTotal = PrepareBlendShapes(source, vertexCount, ref context, read, allocator);
            if (frameTotal == 0) return;
            var dv = new Vector3[vertexCount];
            var dn = new Vector3[vertexCount];
            var dt = new Vector3[vertexCount];
            for (int frame = 0; frame < frameTotal; frame++)
            {
                token.ThrowIfCancellationRequested();
                ReadBlendShapeFrame(source, vertexCount, invDiagonal, ref context, read, frame, dv, dn, dt);
            }
        }

        /// <summary>
        /// HighQuality pose-aware term. Evaluates linear-blend skinning for two representative
        /// joint bends (mirrored 35 degree rotations around the bone X axes), builds plane
        /// quadrics from the deformed triangles and stores them for BuildQuadrics to blend into
        /// the collapse metric. Skipped when the renderer has no valid bones/bindposes, so
        /// HighQuality degrades to Balanced rather than failing.
        /// </summary>
        private static void BuildPoseQuadrics(Mesh source, SkinnedMeshRenderer skin,
            Vector3[] positions, int[][] submeshIndices, Vector3 center, double invDiagonal,
            int vertexCount, ref ReductionContext context, Allocator allocator)
        {
            if (!skin || skin.bones == null || skin.bones.Length == 0) return;
            var bindposes = source.bindposes;
            var boneWeights = source.boneWeights;
            if (bindposes == null || bindposes.Length != skin.bones.Length) return;
            if (boneWeights == null || boneWeights.Length != vertexCount) return;
            for (int i = 0; i < skin.bones.Length; i++)
                if (!skin.bones[i]) return;

            context.PoseQuadric = new NativeArray<double4x4>(vertexCount, allocator,
                NativeArrayOptions.ClearMemory);

            var worldToLocal = skin.transform.worldToLocalMatrix;
            int boneCount = skin.bones.Length;
            var rest = new Matrix4x4[boneCount];
            for (int i = 0; i < boneCount; i++)
                rest[i] = worldToLocal * skin.bones[i].localToWorldMatrix * bindposes[i];

            var basePositions = new double3[vertexCount];
            for (int v = 0; v < vertexCount; v++)
            {
                Vector3 p = positions[v];
                basePositions[v] = new double3(((double)p.x - center.x) * invDiagonal,
                    ((double)p.y - center.y) * invDiagonal,
                    ((double)p.z - center.z) * invDiagonal);
            }

            var poseRotations = new[]
            {
                Matrix4x4.Rotate(Quaternion.Euler(35f, 0f, 0f)),
                Matrix4x4.Rotate(Quaternion.Euler(-35f, 0f, 0f))
            };
            var posed = new Matrix4x4[boneCount];
            var deformed = new double3[vertexCount];
            for (int poseIndex = 0; poseIndex < poseRotations.Length; poseIndex++)
            {
                for (int i = 0; i < boneCount; i++)
                    posed[i] = worldToLocal * (skin.bones[i].localToWorldMatrix * poseRotations[poseIndex]) *
                               bindposes[i];

                for (int v = 0; v < vertexCount; v++)
                {
                    Vector3 local = positions[v];
                    Vector3 delta = Vector3.zero;
                    BoneWeight weight = boneWeights[v];
                    if (weight.weight0 > 0f && (uint)weight.boneIndex0 < (uint)boneCount)
                        delta += PoseDelta(posed[weight.boneIndex0], rest[weight.boneIndex0], local) *
                                 weight.weight0;
                    if (weight.weight1 > 0f && (uint)weight.boneIndex1 < (uint)boneCount)
                        delta += PoseDelta(posed[weight.boneIndex1], rest[weight.boneIndex1], local) *
                                 weight.weight1;
                    if (weight.weight2 > 0f && (uint)weight.boneIndex2 < (uint)boneCount)
                        delta += PoseDelta(posed[weight.boneIndex2], rest[weight.boneIndex2], local) *
                                 weight.weight2;
                    if (weight.weight3 > 0f && (uint)weight.boneIndex3 < (uint)boneCount)
                        delta += PoseDelta(posed[weight.boneIndex3], rest[weight.boneIndex3], local) *
                                 weight.weight3;
                    deformed[v] = basePositions[v] + new double3(delta.x * invDiagonal,
                        delta.y * invDiagonal, delta.z * invDiagonal);
                }

                for (int s = 0; s < submeshIndices.Length; s++)
                {
                    int[] indices = submeshIndices[s];
                    for (int i = 0; i + 2 < indices.Length; i += 3)
                    {
                        int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                        double3 pa = deformed[a];
                        double3 cross = math.cross(deformed[b] - pa, deformed[c] - pa);
                        double weightValue = math.length(cross);
                        if (weightValue <= 1e-24) continue;
                        double3 n = cross / weightValue;
                        double d = -math.dot(n, pa);
                        AddPosePlaneQuadric(context.PoseQuadric, a, n, d, weightValue);
                        AddPosePlaneQuadric(context.PoseQuadric, b, n, d, weightValue);
                        AddPosePlaneQuadric(context.PoseQuadric, c, n, d, weightValue);
                    }
                }
            }
        }

        private static Vector3 PoseDelta(Matrix4x4 posed, Matrix4x4 rest, Vector3 point) =>
            posed.MultiplyPoint3x4(point) - rest.MultiplyPoint3x4(point);

        private static void AddPosePlaneQuadric(NativeArray<double4x4> quadrics, int vertex,
            double3 n, double d, double weight)
        {
            double a = n.x, b = n.y, c = n.z, e = d;
            double w = weight;
            double4x4 q = quadrics[vertex];
            q.c0.x += w * a * a; q.c0.y += w * a * b; q.c0.z += w * a * c; q.c0.w += w * a * e;
            q.c1.y += w * b * b; q.c1.z += w * b * c; q.c1.w += w * b * e;
            q.c2.z += w * c * c; q.c2.w += w * c * e;
            q.c3.w += w * e * e;
            quadrics[vertex] = q;
        }

        private static float3 Scale(Vector3 v, double factor) =>
            new float3((float)(v.x * factor), (float)(v.y * factor), (float)(v.z * factor));

        private static bool IsFinite(Vector3 value) =>
            IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        private static void ComputeFiniteBounds(Vector3[] positions, out Vector3 center, out double diagonal)
        {
            center = Vector3.zero;
            diagonal = double.NaN;
            if (positions == null || positions.Length == 0) return;

            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
            for (int i = 0; i < positions.Length; i++)
            {
                Vector3 position = positions[i];
                if (!IsFinite(position)) return;
                minX = Math.Min(minX, position.x); minY = Math.Min(minY, position.y); minZ = Math.Min(minZ, position.z);
                maxX = Math.Max(maxX, position.x); maxY = Math.Max(maxY, position.y); maxZ = Math.Max(maxZ, position.z);
            }
            center = new Vector3((float)((minX + maxX) * 0.5),
                (float)((minY + maxY) * 0.5), (float)((minZ + maxZ) * 0.5));
            double dx = maxX - minX, dy = maxY - minY, dz = maxZ - minZ;
            diagonal = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        private static Vector3[] CalculateSmoothNormals(Vector3[] positions, List<int> indices)
        {
            var normals = new Vector3[positions.Length];
            for (int i = 0; i + 2 < indices.Count; i += 3)
            {
                int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                Vector3 n = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
                normals[a] += n; normals[b] += n; normals[c] += n;
            }
            for (int i = 0; i < normals.Length; i++)
                normals[i] = normals[i].sqrMagnitude > 1e-20f ? normals[i].normalized : Vector3.up;
            return normals;
        }

        private static Vector3[] CalculateSmoothNormals(Vector3[] positions, int[][] submeshIndices)
        {
            var normals = new Vector3[positions.Length];
            for (int submesh = 0; submesh < submeshIndices.Length; submesh++)
            {
                int[] indices = submeshIndices[submesh];
                for (int i = 0; i + 2 < indices.Length; i += 3)
                {
                    int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                    Vector3 normal = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
                    normals[a] += normal;
                    normals[b] += normal;
                    normals[c] += normal;
                }
            }
            for (int i = 0; i < normals.Length; i++)
                normals[i] = normals[i].sqrMagnitude > 1e-20f ? normals[i].normalized : Vector3.up;
            return normals;
        }

        private static ReductionParams BuildParams(DecimationOptions options, float diagonal, double invDiagonal)
        {
            double positionTol = Math.Max((double)options.SmartLinkPositionTolerance * invDiagonal, 1e-9);
            double weldNormalTol = options.WeldNormalTolerance > 0f
                ? options.WeldNormalTolerance : options.SmartLinkNormalTolerance;
            double weldUvTol = options.WeldUvTolerance > 0f
                ? options.WeldUvTolerance : options.SmartLinkUvTolerance;
            return new ReductionParams
            {
                PositionTol = positionTol,
                WeldTolSq = positionTol * positionTol,
                PairCells = options.SeamPairSearchCells,
                BoundaryMul = (double)options.BoundaryPenalty * options.BoundaryPlaneWeight,
                NormalMul = Math.Min((double)options.NormalWeight, 1.0),
                CurvMul = Math.Min((double)options.CurvatureWeight, 1.0),
                CreaseMul = Math.Min((double)options.NormalWeight, 1.0),
                UvMul = Math.Min((double)options.UvWeight, 1.0),
                ColorMul = Math.Min((double)options.ColorWeight, 1.0),
                MinNormalDot = options.MinimumNormalDot,
                MinQuality = options.MinimumTriangleQuality,
                MaxInfluences = options.MaxBoneInfluences,
                MaxRetries = options.MaxCollapseRetries,
                SmartLinks = options.EnableSmartLink && options.SmartLinkPositionTolerance > 0f,
                SeamSafeCollapse = options.SeamSafeCollapse && options.EnableSmartLink && options.SmartLinkPositionTolerance > 0f,
                LockBoundary = options.LockBoundaryVertices,
                LockBoneBorders = options.LockBoneBorders,
                DominantBoneMin = options.BoneBorderMinDominantWeight,
                WeldNormalDotMin = 1.0 - 0.5 * weldNormalTol * weldNormalTol,
                UvTolSq = weldUvTol * weldUvTol,
                ColorTolSq = (double)options.SmartLinkColorTolerance * options.SmartLinkColorTolerance,
                BoneWeightTol = options.SmartLinkColorTolerance,
                DeltaPosTolSq = positionTol * positionTol,
                DeltaNormalTolSq = weldNormalTol * weldNormalTol,
                QualityMode = (int)options.QualityMode,
                SkinWeightMul = Math.Min((double)options.SkinWeightErrorWeight, 1.0),
                BlendShapeMul = Math.Min((double)options.BlendShapeErrorWeight, 1.0),
                PoseAwareMul = Math.Min((double)options.PoseAwareWeight, 1.0),
                UseBarycentricUv = options.UseBarycentricUvInterpolation,
                PreventUvFoldover = options.PreventUvFoldover,
                UvStretchMul = Math.Min((double)Math.Max(0f, options.UvStretchWeight), 1.0),
                AllowAdaptiveRelaxation = options.AllowAdaptiveRelaxation
            };
        }

        // ---------------------------------------------------------------- no-reduction copy
    }
}
