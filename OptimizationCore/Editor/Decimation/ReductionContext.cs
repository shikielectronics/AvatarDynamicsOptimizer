using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace SHIKI.AvatarOptimization.Decimation
{
    /// <summary>
    /// Exact counters from the collapse loop, copied to DecimationResult.Diagnostics.
    /// </summary>
    internal struct ReductionCounters
    {
        public int VertexMerges;
        public int Welds;
        public int PausedMerges;
        public int ResumedVertices;
        public int RejectedStale;
        public int RejectedLocked;
        public int RejectedFlip;
        public int RejectedNormalDot;
        public int RejectedSliver;
        public int RejectedUvFoldover;
        public int RejectedInvalidPlacement;
        public int RejectedNoPlacement;
        public int RejectedPairedPlacement;
        public int DeferredOverRemaining;
        public int HeapPushes;
        public int HeapPops;
        public int HeapEntriesPeak;
        public int HeapStalePops;
        public int HeapRebuilds;
        public int WeldPairsCreated;
        public int PairedCandidatesCreated;
        public int AcceptedCollapseCostCount;
        public double AcceptedCollapseCostTotal;
        public double AcceptedCollapseCostMax;
    }

    /// <summary>Per-run schedule for the chunked collapse job.</summary>
    internal struct ReductionBudget
    {
        public int CollapseBudget;
        public int MaxPops;
        public int PopsDone;
        public int CollapsesDone;
    }

    /// <summary>Valid only in the opt-in traced job; default jobs carry no trace containers.</summary>
    internal struct DecimationCollapseTraceWriter
    {
        internal const int ContainsWeldFlag = 1;
        internal const int ContainsPairedFlag = 2;
        internal const int ContainsResumeFlag = 4;

        public NativeArray<DecimationCollapseTraceEvent> Events;
        public NativeArray<int> State; // [0]=stored, [1]=dropped, [2]=operation flags

        public bool IsCreated => Events.IsCreated && State.IsCreated;

        public void RecordMerge(int keep, int rem, bool weld, bool paired)
        {
            int flags = (weld ? ContainsWeldFlag : 0) | (paired ? ContainsPairedFlag : 0);
            var kind = weld
                ? paired ? DecimationCollapseTraceEventKind.PairedCandidateWeldMerge : DecimationCollapseTraceEventKind.WeldMerge
                : paired ? DecimationCollapseTraceEventKind.PairedCandidateMerge : DecimationCollapseTraceEventKind.Merge;
            Record(new DecimationCollapseTraceEvent(kind, keep, rem), flags);
        }

        public void RecordResume(int keeper, int resumedVertex, int triangleId, int triangleCorner,
            int triangleVertexA, int triangleVertexB, int triangleVertexC) =>
            Record(new DecimationCollapseTraceEvent(DecimationCollapseTraceEventKind.VertexResumed,
                keeper, resumedVertex, triangleId, triangleCorner, triangleVertexA,
                triangleVertexB, triangleVertexC), ContainsResumeFlag);

        private void Record(DecimationCollapseTraceEvent item, int flags)
        {
            if (!IsCreated) return;
            State[2] |= flags;
            int index = State[0];
            if (index >= Events.Length)
            {
                State[1]++;
                return;
            }
            Events[index] = item;
            State[0] = index + 1;
        }
    }

    /// <summary>Unit-free parameters consumed inside the job (positions live in normalised space).</summary>
    internal struct ReductionParams
    {
        public double PositionTol;        // weld match distance + quantisation cell, normalised units
        public double WeldTolSq;          // squared re-check tolerance for weld pops
        public int PairCells;             // seam pairing search radius in cells, 0 disables
        public double BoundaryMul;        // boundary tangent-plane quadric multiplier
        public double NormalMul;          // per-vertex tangent-plane quadric multiplier
        public double CurvMul;            // curvature plane-triple multiplier
        public double CreaseMul;          // bounded normal-crease attribute penalty
        public double UvMul;              // bounded UV attribute penalty
        public double ColorMul;          // bounded vertex-color attribute penalty
        public double MinNormalDot;       // flip angle threshold
        public double MinQuality;         // sliver threshold, 0 disables
        public int MaxInfluences;         // bone-influence truncation
        public int MaxRetries;            // per-edge re-queue budget after rejections
        public bool SmartLinks;           // weld + seam pairing enabled
        public bool SeamSafeCollapse;     // position-equivalence seam synchronization
        public bool LockBoundary;
        public bool LockBoneBorders;
        public double DominantBoneMin;    // min dominant weight for a bone-border edge
        public double WeldNormalDotMin;   // min normal dot for weld compatibility
        public double UvTolSq;            // squared UV delta tolerance for weld compatibility
        public double ColorTolSq;         // squared color delta tolerance for weld compatibility
        public double BoneWeightTol;      // weight delta tolerance for weld compatibility
        public double DeltaPosTolSq;      // squared blendshape delta tolerance for weld compatibility
        public double DeltaNormalTolSq;   // squared blendshape normal delta tolerance
        public int QualityMode;           // 0 Fast, 1 Balanced, 2 HighQuality
        public double SkinWeightMul;      // phase 4 skin-weight discontinuity penalty weight
        public double BlendShapeMul;      // phase 4 blend-shape delta penalty weight
        public double PoseAwareMul;       // phase 4 representative-pose quadric weight
        public bool UseBarycentricUv;     // independent UV0-UV7 barycentric interpolation
        public bool PreventUvFoldover;    // reject collapses that invert 2D UV0 triangle orientation
        public double UvStretchMul;       // UV-to-3D Jacobian stretch distortion penalty weight
        public bool AllowAdaptiveRelaxation; // relax normal/sliver thresholds if stalled above target
    }

    /// <summary>
    /// A queued edge collapse. A is the survivor, B the removed vertex. PartnerA/PartnerB
    /// describe a seam counterpart collapse executed together with this one (paired seam
    /// collapse) so split seams move as a unit instead of being refused or cracked apart.
    /// </summary>
    internal struct CollapseCandidate
    {
        public int A;
        public int B;
        public double Cost;
        public double3 Position;
        public int VersionA;
        public int VersionB;
        public int PartnerA;
        public int PartnerB;
        public int PartnerVersionA;
        public int PartnerVersionB;
        public int Retries;
        public int Seq;
        public byte Weld;
    }

    /// <summary>Distinct edge-neighbours with shared-triangle counts from an incident scan.</summary>
    internal struct NeighborBuffer : IDisposable
    {
        public NativeList<int> Vertices;
        public NativeList<int> Counts;

        public NeighborBuffer(int capacity, Allocator allocator)
        {
            Vertices = new NativeList<int>(capacity, allocator);
            Counts = new NativeList<int>(capacity, allocator);
        }

        public void Dispose()
        {
            if (Vertices.IsCreated) Vertices.Dispose();
            if (Counts.IsCreated) Counts.Dispose();
        }

        public void Clear()
        {
            Vertices.Clear();
            Counts.Clear();
        }

        public void AddOrCount(int v)
        {
            int count = Vertices.Length;
            for (int i = 0; i < count; i++)
            {
                if (Vertices[i] == v)
                {
                    Counts[i]++;
                    return;
                }
            }
            Vertices.Add(v);
            Counts.Add(1);
        }

        public int Length => Vertices.Length;
        public int Get(int index) => Vertices[index];
        public int GetCount(int index) => Counts[index];
    }

    /// <summary>
    /// Flat-array working data for the reduction job. Created on the managed thread, mutated
    /// only inside the Burst job, read back on the managed thread for mesh output.
    /// All geometry lives in a normalised space where the source bounds diagonal equals 1.
    /// </summary>
    internal partial struct ReductionContext : IDisposable
    {
        public int VertexCount;
        public int TriangleCapacity;
        public int TriCount;
        public int ActiveVertexCount;
        public int NextSeq;
        public bool SetupDone;
        public int LastRemainingWithDeferred;
        public int TargetTriangles;

        public NativeArray<double3> Position;
        public NativeArray<double4x4> Quadric;
        public NativeArray<double4x4> PoseQuadric;
        public NativeArray<int> Head;
        public NativeArray<int> Next;
        public NativeArray<int3> Triangle;
        public NativeArray<byte> TriActive;
        public NativeArray<float3> FaceNormal;
        public NativeArray<int> Submesh;
        public NativeArray<int> Version;
        public NativeArray<int> Locked;
        public NativeArray<float> VertexImportance;
        public bool HasVertexImportance;
        public NativeArray<byte> VertexActive;
        public NativeArray<byte> WasWelded;

        public NativeArray<float4> Normal;
        public NativeArray<float4> Tangent;
        public bool HasTangents;
        public NativeArray<float4> Color;
        public bool HasColors;
        public NativeArray<float4> Uv0;
        public NativeArray<float4> Uv1;
        public NativeArray<float4> Uv2;
        public NativeArray<float4> Uv3;
        public NativeArray<float4> Uv4;
        public NativeArray<float4> Uv5;
        public NativeArray<float4> Uv6;
        public NativeArray<float4> Uv7;
        public NativeArray<int> UvDimension;

        public NativeArray<int> BoneCount;
        public NativeArray<float> BoneIndex;
        public NativeArray<float> BoneWeight;
        public int BoneStride;
        public bool HasBones;

        public NativeList<float3> DeltaVertices;
        public NativeList<float3> DeltaNormals;
        public NativeList<float3> DeltaTangents;
        public int BlendShapeFrameCount;
        public NativeList<double> CollapseCosts;
        public NativeArray<double> AreaSum;
        public NativeArray<int> Degree;
        public NativeArray<int> DominantBone;
        public NativeArray<double> DominantStrength;

        public NativeList<CollapseCandidate> Heap;
        public NativeList<CollapseCandidate> Deferred;
        public int HeapCompactThreshold;
        public NativeList<int> BoneIndexScratch;
        public NativeList<float> BoneWeightScratch;
        public NativeList<int> RefreshIds;
        public NativeArray<int> PauseHead;
        public NativeArray<int> PauseNext;
        public NativeArray<int> SeamNext;
        public NativeArray<byte> IsSeamVertex;
        public NeighborBuffer ScratchA;
        public NeighborBuffer ScratchB;
        public NeighborBuffer ScratchC;
        public NeighborBuffer ScratchD;
        public int BoneLimit;

        // Position buckets: open-addressed cell table with chained vertex lists.
        public NativeArray<int> BucketHead;
        public NativeArray<int> BucketX;
        public NativeArray<int> BucketY;
        public NativeArray<int> BucketZ;
        public NativeArray<byte> BucketOccupied;
        public NativeArray<byte> BucketDeleted;
        public NativeList<int> BucketVertexNext;
        public NativeList<int> BucketVertex;
        public NativeArray<int3> Quantized;
        public int BucketMask;
        public double BucketInvCellSize;
        public bool HasPositionBuckets;

        public ReductionParams P;
        public ReductionCounters Counters;
        public int Stalled;
        public int RelaxationStage;

        public void Dispose()
        {
            if (Position.IsCreated) Position.Dispose();
            if (Quadric.IsCreated) Quadric.Dispose();
            if (PoseQuadric.IsCreated) PoseQuadric.Dispose();
            if (Head.IsCreated) Head.Dispose();
            if (Next.IsCreated) Next.Dispose();
            if (Triangle.IsCreated) Triangle.Dispose();
            if (TriActive.IsCreated) TriActive.Dispose();
            if (FaceNormal.IsCreated) FaceNormal.Dispose();
            if (Submesh.IsCreated) Submesh.Dispose();
            if (Version.IsCreated) Version.Dispose();
            if (Locked.IsCreated) Locked.Dispose();
            if (VertexImportance.IsCreated) VertexImportance.Dispose();
            if (VertexActive.IsCreated) VertexActive.Dispose();
            if (WasWelded.IsCreated) WasWelded.Dispose();
            if (Normal.IsCreated) Normal.Dispose();
            if (Tangent.IsCreated) Tangent.Dispose();
            if (Color.IsCreated) Color.Dispose();
            if (Uv0.IsCreated) Uv0.Dispose();
            if (Uv1.IsCreated) Uv1.Dispose();
            if (Uv2.IsCreated) Uv2.Dispose();
            if (Uv3.IsCreated) Uv3.Dispose();
            if (Uv4.IsCreated) Uv4.Dispose();
            if (Uv5.IsCreated) Uv5.Dispose();
            if (Uv6.IsCreated) Uv6.Dispose();
            if (Uv7.IsCreated) Uv7.Dispose();
            if (UvDimension.IsCreated) UvDimension.Dispose();
            if (BoneCount.IsCreated) BoneCount.Dispose();
            if (BoneIndex.IsCreated) BoneIndex.Dispose();
            if (BoneWeight.IsCreated) BoneWeight.Dispose();
            if (DeltaVertices.IsCreated) DeltaVertices.Dispose();
            if (DeltaNormals.IsCreated) DeltaNormals.Dispose();
            if (DeltaTangents.IsCreated) DeltaTangents.Dispose();
            if (CollapseCosts.IsCreated) CollapseCosts.Dispose();
            if (AreaSum.IsCreated) AreaSum.Dispose();
            if (Degree.IsCreated) Degree.Dispose();
            if (DominantBone.IsCreated) DominantBone.Dispose();
            if (DominantStrength.IsCreated) DominantStrength.Dispose();
            if (Heap.IsCreated) Heap.Dispose();
            if (Deferred.IsCreated) Deferred.Dispose();
            if (BoneIndexScratch.IsCreated) BoneIndexScratch.Dispose();
            if (BoneWeightScratch.IsCreated) BoneWeightScratch.Dispose();
            if (RefreshIds.IsCreated) RefreshIds.Dispose();
            if (PauseHead.IsCreated) PauseHead.Dispose();
            if (PauseNext.IsCreated) PauseNext.Dispose();
            if (SeamNext.IsCreated) SeamNext.Dispose();
            if (IsSeamVertex.IsCreated) IsSeamVertex.Dispose();
            if (ScratchA.Vertices.IsCreated) ScratchA.Dispose();
            if (ScratchB.Vertices.IsCreated) ScratchB.Dispose();
            if (ScratchC.Vertices.IsCreated) ScratchC.Dispose();
            if (ScratchD.Vertices.IsCreated) ScratchD.Dispose();
            if (BucketHead.IsCreated) BucketHead.Dispose();
            if (BucketX.IsCreated) BucketX.Dispose();
            if (BucketY.IsCreated) BucketY.Dispose();
            if (BucketZ.IsCreated) BucketZ.Dispose();
            if (BucketOccupied.IsCreated) BucketOccupied.Dispose();
            if (BucketDeleted.IsCreated) BucketDeleted.Dispose();
            if (BucketVertexNext.IsCreated) BucketVertexNext.Dispose();
            if (BucketVertex.IsCreated) BucketVertex.Dispose();
            if (Quantized.IsCreated) Quantized.Dispose();
        }

        public NativeArray<float4> GetUv(int channel)
        {
            switch (channel)
            {
                case 0: return Uv0;
                case 1: return Uv1;
                case 2: return Uv2;
                case 3: return Uv3;
                case 4: return Uv4;
                case 5: return Uv5;
                case 6: return Uv6;
                default: return Uv7;
            }
        }

        public void InitHeap(int initialCapacity) => InitHeap(initialCapacity, Allocator.TempJob);

        public void InitHeap(int initialCapacity, Allocator allocator)
        {
            Heap = new NativeList<CollapseCandidate>(initialCapacity, allocator);
            Deferred = new NativeList<CollapseCandidate>(1024, allocator);
            BoneIndexScratch = new NativeList<int>(math.max(1, BoneStride * 2), allocator);
            BoneWeightScratch = new NativeList<float>(math.max(1, BoneStride * 2), allocator);
            RefreshIds = new NativeList<int>(64, allocator);
            PauseHead = new NativeArray<int>(VertexCount, allocator);
            PauseNext = new NativeArray<int>(VertexCount, allocator);
            SeamNext = new NativeArray<int>(VertexCount, allocator);
            IsSeamVertex = new NativeArray<byte>(VertexCount, allocator, NativeArrayOptions.ClearMemory);
            for (int i = 0; i < VertexCount; i++) { PauseHead[i] = -1; PauseNext[i] = -1; SeamNext[i] = i; }
            ScratchA = new NeighborBuffer(64, allocator);
            ScratchB = new NeighborBuffer(64, allocator);
            ScratchC = new NeighborBuffer(64, allocator);
            ScratchD = new NeighborBuffer(64, allocator);
            long threshold = (long)initialCapacity * 3L;
            HeapCompactThreshold = (int)math.max(4096L, math.min(threshold, 6_000_000L));
        }

        /// <summary>
        /// Ensure optional containers are valid job data even when their source feature is
        /// absent. A one-element backing allocation keeps the safety handle constructed; the
        /// presence flags and channel dimensions continue to control whether data is used.
        /// </summary>
        public void EnsureOptionalJobContainersCreated() =>
            EnsureOptionalJobContainersCreated(Allocator.TempJob);

        public void EnsureOptionalJobContainersCreated(Allocator allocator)
        {
            if (!Tangent.IsCreated) Tangent = new NativeArray<float4>(1, allocator);
            if (!Color.IsCreated) Color = new NativeArray<float4>(1, allocator);

            if (!Uv0.IsCreated) Uv0 = new NativeArray<float4>(1, allocator);
            if (!Uv1.IsCreated) Uv1 = new NativeArray<float4>(1, allocator);
            if (!Uv2.IsCreated) Uv2 = new NativeArray<float4>(1, allocator);
            if (!Uv3.IsCreated) Uv3 = new NativeArray<float4>(1, allocator);
            if (!Uv4.IsCreated) Uv4 = new NativeArray<float4>(1, allocator);
            if (!Uv5.IsCreated) Uv5 = new NativeArray<float4>(1, allocator);
            if (!Uv6.IsCreated) Uv6 = new NativeArray<float4>(1, allocator);
            if (!Uv7.IsCreated) Uv7 = new NativeArray<float4>(1, allocator);

            if (!BoneCount.IsCreated) BoneCount = new NativeArray<int>(1, allocator);
            if (!BoneIndex.IsCreated) BoneIndex = new NativeArray<float>(1, allocator);
            if (!BoneWeight.IsCreated) BoneWeight = new NativeArray<float>(1, allocator);
            if (!DominantBone.IsCreated) DominantBone = new NativeArray<int>(1, allocator);
            if (!DominantStrength.IsCreated) DominantStrength = new NativeArray<double>(1, allocator);

            if (!DeltaVertices.IsCreated) DeltaVertices = new NativeList<float3>(1, allocator);
            if (!DeltaNormals.IsCreated) DeltaNormals = new NativeList<float3>(1, allocator);
            if (!DeltaTangents.IsCreated) DeltaTangents = new NativeList<float3>(1, allocator);

            if (!BucketHead.IsCreated) BucketHead = new NativeArray<int>(1, allocator);
            if (!BucketX.IsCreated) BucketX = new NativeArray<int>(1, allocator);
            if (!BucketY.IsCreated) BucketY = new NativeArray<int>(1, allocator);
            if (!BucketZ.IsCreated) BucketZ = new NativeArray<int>(1, allocator);
            if (!BucketOccupied.IsCreated) BucketOccupied = new NativeArray<byte>(1, allocator);
            if (!BucketDeleted.IsCreated) BucketDeleted = new NativeArray<byte>(1, allocator);
            if (!BucketVertexNext.IsCreated) BucketVertexNext = new NativeList<int>(1, allocator);
            if (!BucketVertex.IsCreated) BucketVertex = new NativeList<int>(1, allocator);
            if (!Quantized.IsCreated) Quantized = new NativeArray<int3>(1, allocator);

            if (!PoseQuadric.IsCreated) PoseQuadric = new NativeArray<double4x4>(1, allocator);
            if (!VertexImportance.IsCreated) VertexImportance = new NativeArray<float>(1, allocator);

            if (!Position.IsCreated || !Quadric.IsCreated || !Head.IsCreated || !Next.IsCreated ||
                !Triangle.IsCreated || !TriActive.IsCreated || !FaceNormal.IsCreated || !Submesh.IsCreated ||
                !Version.IsCreated || !Locked.IsCreated || !VertexActive.IsCreated || !WasWelded.IsCreated ||
                !Normal.IsCreated || !UvDimension.IsCreated || !CollapseCosts.IsCreated ||
                !AreaSum.IsCreated || !Degree.IsCreated || !Heap.IsCreated || !Deferred.IsCreated ||
                !BoneIndexScratch.IsCreated || !BoneWeightScratch.IsCreated || !RefreshIds.IsCreated ||
                !PauseHead.IsCreated || !PauseNext.IsCreated ||
                !SeamNext.IsCreated || !IsSeamVertex.IsCreated ||
                !ScratchA.Vertices.IsCreated || !ScratchA.Counts.IsCreated ||
                !ScratchB.Vertices.IsCreated || !ScratchB.Counts.IsCreated ||
                !ScratchC.Vertices.IsCreated || !ScratchC.Counts.IsCreated ||
                !ScratchD.Vertices.IsCreated || !ScratchD.Counts.IsCreated ||
                !Tangent.IsCreated || !Color.IsCreated ||
                !Uv0.IsCreated || !Uv1.IsCreated || !Uv2.IsCreated || !Uv3.IsCreated ||
                !Uv4.IsCreated || !Uv5.IsCreated || !Uv6.IsCreated || !Uv7.IsCreated ||
                !BoneCount.IsCreated || !BoneIndex.IsCreated || !BoneWeight.IsCreated ||
                !DominantBone.IsCreated || !DominantStrength.IsCreated ||
                !DeltaVertices.IsCreated || !DeltaNormals.IsCreated || !DeltaTangents.IsCreated ||
                !BucketHead.IsCreated || !BucketX.IsCreated || !BucketY.IsCreated || !BucketZ.IsCreated ||
                !BucketOccupied.IsCreated || !BucketDeleted.IsCreated ||
                !BucketVertexNext.IsCreated || !BucketVertex.IsCreated ||
                !Quantized.IsCreated)
                throw new InvalidOperationException("The decimation job context contains an uninitialized native container.");
        }

        // ---------------------------------------------------------------- buckets

        public void BuildPositionBuckets(double cellSize) =>
            BuildPositionBuckets(cellSize, Allocator.TempJob);

        public void BuildPositionBuckets(double cellSize, Allocator allocator)
        {
            int capacity = 16;
            while (capacity < VertexCount * 2) capacity <<= 1;
            BucketMask = capacity - 1;
            BucketHead = new NativeArray<int>(capacity, allocator);
            BucketX = new NativeArray<int>(capacity, allocator, NativeArrayOptions.UninitializedMemory);
            BucketY = new NativeArray<int>(capacity, allocator, NativeArrayOptions.UninitializedMemory);
            BucketZ = new NativeArray<int>(capacity, allocator, NativeArrayOptions.UninitializedMemory);
            BucketOccupied = new NativeArray<byte>(capacity, allocator);
            BucketDeleted = new NativeArray<byte>(capacity, allocator);
            BucketVertexNext = new NativeList<int>(VertexCount, allocator);
            BucketVertex = new NativeList<int>(VertexCount, allocator);
            Quantized = new NativeArray<int3>(VertexCount, allocator, NativeArrayOptions.UninitializedMemory);
            HasPositionBuckets = true;
            double inv = 1.0 / math.max(cellSize, 1e-9);
            BucketInvCellSize = inv;
            for (int v = 0; v < VertexCount; v++)
            {
                double3 p = Position[v];
                int3 q = new int3(
                    (int)math.floor(p.x * inv),
                    (int)math.floor(p.y * inv),
                    (int)math.floor(p.z * inv));
                Quantized[v] = q;
                int slot = FindOrCreateCell(q);
                BucketVertex.Add(v);
                BucketVertexNext.Add(BucketHead[slot]);
                BucketHead[slot] = BucketVertex.Length - 1;
            }
        }

        private static uint HashXYZ(int3 q)
        {
            uint h = 2166136261u;
            h = (h ^ (uint)q.x) * 16777619u;
            h = (h ^ (uint)q.y) * 16777619u;
            h = (h ^ (uint)q.z) * 16777619u;
            return h;
        }

        private int FindOrCreateCell(int3 q)
        {
            int index = (int)(HashXYZ(q) & 0x7fffffff) & BucketMask;
            int firstDeleted = -1;
            for (int guard = 0; guard <= BucketMask; guard++)
            {
                if (BucketOccupied[index] == 0)
                {
                    index = firstDeleted >= 0 ? firstDeleted : index;
                    BucketOccupied[index] = 1;
                    BucketDeleted[index] = 0;
                    BucketX[index] = q.x;
                    BucketY[index] = q.y;
                    BucketZ[index] = q.z;
                    BucketHead[index] = -1;
                    return index;
                }
                if (BucketDeleted[index] != 0)
                {
                    if (firstDeleted < 0) firstDeleted = index;
                }
                else if (BucketX[index] == q.x && BucketY[index] == q.y && BucketZ[index] == q.z)
                    return index;
                index = (index + 1) & BucketMask;
            }
            if (firstDeleted < 0) return -1;
            BucketOccupied[firstDeleted] = 1;
            BucketDeleted[firstDeleted] = 0;
            BucketX[firstDeleted] = q.x;
            BucketY[firstDeleted] = q.y;
            BucketZ[firstDeleted] = q.z;
            BucketHead[firstDeleted] = -1;
            return firstDeleted;
        }

        public int FindCell(int3 q)
        {
            if (!HasPositionBuckets) return -1;
            int index = (int)(HashXYZ(q) & 0x7fffffff) & BucketMask;
            for (int guard = 0; guard <= BucketMask; guard++)
            {
                if (BucketOccupied[index] == 0) return -1;
                if (BucketDeleted[index] == 0 &&
                    BucketX[index] == q.x && BucketY[index] == q.y && BucketZ[index] == q.z) return index;
                index = (index + 1) & BucketMask;
            }
            return -1;
        }

        /// <summary>Moves a live vertex between position buckets after its position changes.</summary>
        public void UpdatePositionBucket(int vertex)
        {
            if (!HasPositionBuckets || !Alive(vertex)) return;
            double3 position = Position[vertex];
            int3 next = new int3(
                (int)math.floor(position.x * BucketInvCellSize),
                (int)math.floor(position.y * BucketInvCellSize),
                (int)math.floor(position.z * BucketInvCellSize));
            int3 previous = Quantized[vertex];
            if (next.x == previous.x && next.y == previous.y && next.z == previous.z) return;

            int oldSlot = FindCell(previous);
            if (oldSlot >= 0)
            {
                int prior = -1;
                for (int node = BucketHead[oldSlot]; node >= 0; node = BucketVertexNext[node])
                {
                    if (BucketVertex[node] != vertex) { prior = node; continue; }
                    if (prior < 0) BucketHead[oldSlot] = BucketVertexNext[node];
                    else BucketVertexNext[prior] = BucketVertexNext[node];
                    break;
                }
                if (BucketHead[oldSlot] < 0) BucketDeleted[oldSlot] = 1;
            }

            int newSlot = FindOrCreateCell(next);
            if (newSlot < 0) return;
            BucketVertexNext[vertex] = BucketHead[newSlot];
            BucketHead[newSlot] = vertex;
            Quantized[vertex] = next;
        }

        // ---------------------------------------------------------------- core scans

        public bool Alive(int v) => VertexActive[v] != 0;

        /// <summary>
        /// Scans a's incident triangles. Collects distinct neighbours with shared-triangle
        /// counts (count == 1 marks a boundary edge) and returns the number of triangles that
        /// contain both a and b (the triangle reduction of the collapse). -1 means the edge is
        /// gone. With b == -1 the scan only builds the neighbour list and returns 0.
        /// </summary>
        public int PrepareMerge(int a, int b, ref NeighborBuffer neighbors)
        {
            neighbors.Clear();
            if (a == b || !Alive(a)) return -1;
            if (b >= 0 && !Alive(b)) return -1;
            int shared = 0;
            for (int node = Head[a]; node >= 0; node = Next[node])
            {
                int t = node / 3;
                if (TriActive[t] == 0) continue;
                int3 tri = Triangle[t];
                int o0, o1;
                if (tri.x == a) { o0 = tri.y; o1 = tri.z; }
                else if (tri.y == a) { o0 = tri.z; o1 = tri.x; }
                else if (tri.z == a) { o0 = tri.x; o1 = tri.y; }
                else continue;
                if (b >= 0 && (o0 == b || o1 == b))
                {
                    shared++;
                    continue;
                }
                neighbors.AddOrCount(o0);
                neighbors.AddOrCount(o1);
            }
            if (b >= 0 && shared == 0) return -1;
            return shared;
        }

        public int CountSharedTriangles(int a, int b)
        {
            int count = 0;
            for (int node = Head[a]; node >= 0; node = Next[node])
            {
                int t = node / 3;
                if (TriActive[t] == 0) continue;
                int3 tri = Triangle[t];
                if (tri.x != a && tri.y != a && tri.z != a) continue;
                if (tri.x == b || tri.y == b || tri.z == b) count++;
            }
            return count;
        }

        /// <summary>
        /// Enforces the edge link condition before paired seam collapses. A manifold edge has
        /// one or two shared faces and exactly that many distinct common link vertices.
        /// </summary>
        public bool HasValidLinkCondition(int a, int b, int sharedTriangles)
        {
            if (!Alive(a) || !Alive(b) || a == b || sharedTriangles < 1 || sharedTriangles > 2)
                return false;

            int commonLinks = 0;
            for (int nodeA = Head[a]; nodeA >= 0; nodeA = Next[nodeA])
            {
                int triangleA = nodeA / 3;
                if (TriActive[triangleA] == 0) continue;
                int3 triA = Triangle[triangleA];
                int c0 = triA.x == a ? triA.y : triA.x;
                int c1 = triA.z;
                if (triA.y == a) { c0 = triA.x; c1 = triA.z; }
                else if (triA.z == a) { c0 = triA.x; c1 = triA.y; }

                if (c0 != b && IsFirstLinkNeighbor(a, nodeA, c0) && IsLinkNeighbor(b, c0)) commonLinks++;
                if (c1 != a && c1 != b && IsFirstLinkNeighbor(a, nodeA, c1) && IsLinkNeighbor(b, c1)) commonLinks++;
                if (commonLinks > sharedTriangles) return false;
            }
            return commonLinks == sharedTriangles;
        }

        private bool IsFirstLinkNeighbor(int vertex, int currentNode, int candidate)
        {
            if (candidate == vertex) return false;
            for (int node = Head[vertex]; node >= 0 && node != currentNode; node = Next[node])
            {
                int triangle = node / 3;
                if (TriActive[triangle] == 0) continue;
                int3 tri = Triangle[triangle];
                if (tri.x == candidate || tri.y == candidate || tri.z == candidate) return false;
            }
            return true;
        }

        private bool IsLinkNeighbor(int vertex, int candidate)
        {
            for (int node = Head[vertex]; node >= 0; node = Next[node])
            {
                int triangle = node / 3;
                if (TriActive[triangle] == 0) continue;
                int3 tri = Triangle[triangle];
                if (tri.x == candidate || tri.y == candidate || tri.z == candidate) return true;
            }
            return false;
        }

        // ---------------------------------------------------------------- quadrics

        /// <summary>
        /// Face normals, area-weighted plane quadrics and per-vertex accumulators, then the
        /// bounded tangent-plane / curvature quadrics per vertex. Positions are normalised, so
        /// all weights are unit-free and comparable (plane weight = 2*area in unit space).
        /// </summary>
        public void BuildQuadrics(ref NativeArray<double> areaSum, ref NativeArray<int> degree)
        {
            for (int t = 0; t < TriangleCapacity; t++)
            {
                if (TriActive[t] == 0) continue;
                int3 tri = Triangle[t];
                double3 pa = Position[tri.x];
                double3 pb = Position[tri.y];
                double3 pc = Position[tri.z];
                double3 cross = math.cross(pb - pa, pc - pa);
                double length = math.length(cross);
                if (length <= 1e-24)
                {
                    // Degenerate face: explicit zero so validation skips the normal test rather
                    // than reading uninitialised memory.
                    FaceNormal[t] = float3.zero;
                    continue;
                }
                double3 n = cross / length;
                FaceNormal[t] = (float3)n;
                double weight = length;
                AddPlaneQuadric(tri.x, n, -math.dot(n, pa), weight);
                AddPlaneQuadric(tri.y, n, -math.dot(n, pa), weight);
                AddPlaneQuadric(tri.z, n, -math.dot(n, pa), weight);
                areaSum[tri.x] += weight;
                areaSum[tri.y] += weight;
                areaSum[tri.z] += weight;
                degree[tri.x]++;
                degree[tri.y]++;
                degree[tri.z]++;
            }
            if (Normal.IsCreated && (P.NormalMul > 0.0 || P.CurvMul > 0.0))
            {
                // Tangent-plane constraint quadric: keeps vertices riding on their local
                // surface plane, which suppresses spikes and drift on curved regions.
                // (Curvature-aware cost shaping itself lives in AttributePenalty, matching
                // the Hoppe-style penalty term; offset plane copies are placement-neutral.)
                for (int v = 0; v < VertexCount; v++)
                {
                    double area = areaSum[v];
                    if (area <= 0.0) continue;
                    double3 n = (double3)Normal[v].xyz;
                    double nsq = math.lengthsq(n);
                    if (nsq <= 1e-12) continue;
                    n = n / math.sqrt(nsq);
                    double d = -math.dot(n, Position[v]);
                    AddPlaneQuadric(v, n, d, area * (P.NormalMul + P.CurvMul));
                }
            }
            if (P.QualityMode >= 2 && PoseQuadric.IsCreated && PoseQuadric.Length >= VertexCount &&
                P.PoseAwareMul > 0.0)
            {
                double scale = P.PoseAwareMul;
                for (int v = 0; v < VertexCount; v++)
                {
                    double4x4 pose = PoseQuadric[v];
                    double4x4 q = Quadric[v];
                    q.c0 += pose.c0 * scale;
                    q.c1 += pose.c1 * scale;
                    q.c2 += pose.c2 * scale;
                    q.c3 += pose.c3 * scale;
                    Quadric[v] = q;
                }
            }
            if (HasVertexImportance && VertexImportance.IsCreated && VertexImportance.Length >= VertexCount)
            {
                for (int v = 0; v < VertexCount; v++)
                {
                    double imp = math.max(1.0, (double)VertexImportance[v]);
                    if (imp <= 1.0 + 1e-6) continue;
                    double4x4 q = Quadric[v];
                    q.c0 *= imp;
                    q.c1 *= imp;
                    q.c2 *= imp;
                    q.c3 *= imp;
                    Quadric[v] = q;
                }
            }
        }

        public double GetEdgeImportance(int a, int b)
        {
            if (!HasVertexImportance || !VertexImportance.IsCreated) return 1.0;
            return math.max(1.0, math.max((double)VertexImportance[a], (double)VertexImportance[b]));
        }

        private void AddPlaneQuadric(int v, double3 n, double d, double weight)
        {
            if (weight <= 0.0) return;
            double a = n.x, b = n.y, c = n.z, e = d;
            double w = weight;
            double4x4 q = Quadric[v];
            q.c0.x += w * a * a; q.c0.y += w * a * b; q.c0.z += w * a * c; q.c0.w += w * a * e;
            q.c1.y += w * b * b; q.c1.z += w * b * c; q.c1.w += w * b * e;
            q.c2.z += w * c * c; q.c2.w += w * c * e;
            q.c3.w += w * e * e;
            Quadric[v] = q;
        }

        public static double EvaluateQuadric(in double4x4 q, double3 p)
        {
            double x = p.x, y = p.y, z = p.z;
            return q.c0.x * x * x + 2.0 * q.c0.y * x * y + 2.0 * q.c0.z * x * z + 2.0 * q.c0.w * x
                 + q.c1.y * y * y + 2.0 * q.c1.z * y * z + 2.0 * q.c1.w * y
                 + q.c2.z * z * z + 2.0 * q.c2.w * z
                 + q.c3.w;
        }

        // ---------------------------------------------------------------- placement

        /// <summary>
        /// Optimal placement for a merged vertex, preferring an interior point: the full 3D
        /// quadric optimum when the system is well conditioned and near the edge, otherwise the
        /// parabola minimiser along the edge clamped to the interior, otherwise the midpoint.
        /// This is the fix for the previous engine collapsing onto edge endpoints on flat
        /// strips (degenerate collapses -> mass flip-rejection -> stall).
        /// </summary>
        public void SolvePlacement(double4x4 q, double3 pa, double3 pb, int retry, out double3 p, out double t)
        {
            double3 edge = pb - pa;
            double edgeLenSq = math.lengthsq(edge);
            double3 mid = (pa + pb) * 0.5;

            if (retry <= 0)
            {
                double3 opt;
                if (SolveOptimum(q, out opt))
                {
                    double edgeLength = math.sqrt(edgeLenSq);
                    double projectedT = math.clamp(math.dot(opt - pa, edge) / edgeLenSq, 0.0, 1.0);
                    double3 projected = pa + edge * projectedT;
                    double maxOffset = math.max(edgeLength * 0.2, P.PositionTol);
                    if (math.lengthsq(opt - projected) <= maxOffset * maxOffset)
                    {
                        p = opt;
                        t = projectedT;
                        return;
                    }
                }
            }

            if (edgeLenSq <= 1e-24)
            {
                p = pa;
                t = 0.5;
                return;
            }

            double e0 = EvaluateQuadric(q, pa);
            double e1 = EvaluateQuadric(q, pb);
            double eh = EvaluateQuadric(q, mid);
            double curvature = 2.0 * (e0 + e1 - 2.0 * eh);
            double best = math.abs(curvature) > 1e-18
                ? 0.5 + (e0 - e1) / (2.0 * curvature) : 0.5;
            best = math.clamp(best, 0.05, 0.95);
            p = pa + edge * best;
            t = best;
        }

        private bool SolveOptimum(in double4x4 q, out double3 point)
        {
            point = default;
            double3x3 a = new double3x3(
                q.c0.x, q.c0.y, q.c0.z,
                q.c0.y, q.c1.y, q.c1.z,
                q.c0.z, q.c1.z, q.c2.z);
            double det = math.determinant(a);
            double diag = math.abs(q.c0.x) + math.abs(q.c1.y) + math.abs(q.c2.z);
            if (diag <= 1e-30) return false;
            double scale = diag * diag * diag;
            if (math.abs(det) <= 1e-9 * scale) return false;
            double3 rhs = -new double3(q.c0.w, q.c1.w, q.c2.w);
            double3 solved = math.mul(math.inverse(a), rhs);
            if (!IsFinite(solved)) return false;
            if (math.lengthsq(solved) > 16.0) return false; // normalised space: bounds diagonal == 1
            point = solved;
            return true;
        }

        public static bool IsFinite3(double3 v) =>
            !double.IsNaN(v.x) && !double.IsInfinity(v.x) &&
            !double.IsNaN(v.y) && !double.IsInfinity(v.y) &&
            !double.IsNaN(v.z) && !double.IsInfinity(v.z);

        private static bool IsFinite(double3 v) => IsFinite3(v);

        // ---------------------------------------------------------------- cost model

        /// <summary>
        /// Bounded attribute penalty. The penalty is proportional to the squared edge length in
        /// normalised space (same unit as the quadric cost of the collapse), never to a global
        /// scale squared, so it can never dominate geometry by orders of magnitude.
        /// </summary>
        public double AttributePenalty(int a, int b)
        {
            double edgeSq = math.lengthsq(Position[a] - Position[b]);
            double penalty = 0.0;
            if (Normal.IsCreated && P.CreaseMul > 0.0)
            {
                double3 na = (double3)Normal[a].xyz;
                double3 nb = (double3)Normal[b].xyz;
                double la = math.lengthsq(na), lb = math.lengthsq(nb);
                if (la > 1e-12 && lb > 1e-12)
                {
                    double dot = math.clamp(math.dot(na, nb) / math.sqrt(la * lb), -1.0, 1.0);
                    double crease = 1.0 - dot;
                    penalty += math.min(P.CreaseMul, 1.0) * math.min(crease * crease, 4.0);
                }
            }
            if (P.UvMul > 0.0)
            {
                for (int channel = 0; channel < 8; channel++)
                {
                    NativeArray<float4> uv = GetUv(channel);
                    if (UvDimension[channel] <= 0 || !uv.IsCreated) continue;
                    double4 d = uv[a] - uv[b];
                    penalty += math.min(P.UvMul, 1.0) * math.min(math.dot(d, d), 1.0);
                }
            }
            if (HasColors && P.ColorMul > 0.0)
            {
                double4 d = Color[a] - Color[b];
                penalty += math.min(P.ColorMul, 1.0) * math.min(math.dot(d, d), 1.0);
            }
            if (P.QualityMode >= 1)
            {
                if (P.SkinWeightMul > 0.0 && HasBones)
                {
                    int countA = BoneCount[a];
                    int countB = BoneCount[b];
                    int baseA = a * BoneStride;
                    int baseB = b * BoneStride;
                    double l1 = 0.0;
                    for (int i = 0; i < countA; i++)
                    {
                        int bone = (int)BoneIndex[baseA + i];
                        double wa = BoneWeight[baseA + i];
                        double wb = 0.0;
                        for (int j = 0; j < countB; j++)
                        {
                            if ((int)BoneIndex[baseB + j] == bone)
                            {
                                wb = BoneWeight[baseB + j];
                                break;
                            }
                        }
                        l1 += math.abs(wa - wb);
                    }
                    for (int j = 0; j < countB; j++)
                    {
                        int bone = (int)BoneIndex[baseB + j];
                        bool present = false;
                        for (int i = 0; i < countA; i++)
                        {
                            if ((int)BoneIndex[baseA + i] == bone) { present = true; break; }
                        }
                        if (!present) l1 += BoneWeight[baseB + j];
                    }
                    penalty += math.min(P.SkinWeightMul, 1.0) * math.min(l1, 2.0);
                }
                if (P.BlendShapeMul > 0.0 && BlendShapeFrameCount > 0)
                {
                    double delta = 0.0;
                    for (int f = 0; f < BlendShapeFrameCount; f++)
                    {
                        int oa = f * VertexCount + a;
                        int ob = f * VertexCount + b;
                        double lengthSq = math.lengthsq((double3)(DeltaVertices[oa] - DeltaVertices[ob]));
                        delta += math.min(math.sqrt(lengthSq), 1.0);
                    }
                    penalty += math.min(P.BlendShapeMul, 1.0) * math.min(delta, 8.0);
                }
            }
            return penalty * edgeSq;
        }

        // ---------------------------------------------------------------- validation

        public const int RejectNone = 0;
        public const int RejectFlip = 1;
        public const int RejectNormalDot = 2;
        public const int RejectSliver = 3;
        public const int RejectUvFoldover = 4;

        /// <summary>
        /// Flip / normal-dot / sliver / UV-foldover validation of collapse (a,b) at position p.
        /// Both endpoint fans are checked; faces containing both endpoints are omitted because
        /// they disappear.
        /// </summary>
        public int ValidateMerge(int a, int b, double3 p)
        {
            int result = ValidateFan(a, a, b, p);
            if (result != RejectNone) return result;
            result = ValidateFan(b, a, b, p);
            if (result != RejectNone) return result;
            if (P.PreventUvFoldover && UvDimension[0] >= 2 && Uv0.IsCreated && RelaxationStage < 2)
            {
                double3 pa = Position[a];
                double3 pb = Position[b];
                double3 axis = pa - pb;
                double axisLenSq = math.lengthsq(axis);
                double t = axisLenSq > 1e-24 ? math.clamp(math.dot(p - pb, axis) / axisLenSq, 0.0, 1.0) : 1.0;
                double2 candUv = math.lerp((double2)Uv0[b].xy, (double2)Uv0[a].xy, t);
                result = ValidateUvFoldoverFan(a, a, b, candUv);
                if (result != RejectNone) return result;
                result = ValidateUvFoldoverFan(b, a, b, candUv);
            }
            return result;
        }

        private int ValidateUvFoldoverFan(int vertex, int a, int b, double2 candUv)
        {
            for (int node = Head[vertex]; node >= 0; node = Next[node])
            {
                int t = node / 3;
                if (TriActive[t] == 0) continue;
                int3 tri = Triangle[t];
                bool hasA = tri.x == a || tri.y == a || tri.z == a;
                bool hasB = tri.x == b || tri.y == b || tri.z == b;
                if (!hasA && !hasB) continue;
                if (hasA && hasB) continue;

                double2 u0 = (double2)Uv0[tri.x].xy;
                double2 u1 = (double2)Uv0[tri.y].xy;
                double2 u2 = (double2)Uv0[tri.z].xy;
                double areaBefore = (u1.x - u0.x) * (u2.y - u0.y) - (u1.y - u0.y) * (u2.x - u0.x);
                if (math.abs(areaBefore) <= 1e-10) continue;

                double2 n0 = (tri.x == a || tri.x == b) ? candUv : u0;
                double2 n1 = (tri.y == a || tri.y == b) ? candUv : u1;
                double2 n2 = (tri.z == a || tri.z == b) ? candUv : u2;
                double areaAfter = (n1.x - n0.x) * (n2.y - n0.y) - (n1.y - n0.y) * (n2.x - n0.x);
                if (areaBefore * areaAfter <= 0.0) return RejectUvFoldover;
            }
            return RejectNone;
        }

        private int ValidateFan(int vertex, int a, int b, double3 p)
        {
            double minDot = P.MinNormalDot;
            double minQuality = P.MinQuality;
            for (int node = Head[vertex]; node >= 0; node = Next[node])
            {
                int t = node / 3;
                if (TriActive[t] == 0) continue;
                int3 tri = Triangle[t];
                bool hasA = tri.x == a || tri.y == a || tri.z == a;
                bool hasB = tri.x == b || tri.y == b || tri.z == b;
                if (!hasA && !hasB) continue;
                if (hasA && hasB) continue;

                double3 p0 = tri.x == a || tri.x == b ? p : Position[tri.x];
                double3 p1 = tri.y == a || tri.y == b ? p : Position[tri.y];
                double3 p2 = tri.z == a || tri.z == b ? p : Position[tri.z];
                double3 e1 = p1 - p0;
                double3 e2 = p2 - p0;
                double3 cross = math.cross(e1, e2);
                double area2 = math.length(cross);
                if (area2 <= 1e-20) return RejectFlip;
                if (minDot > -1.0)
                {
                    double3 fn = (double3)FaceNormal[t];
                    double fnLen = math.length(fn);
                    if (fnLen > 1e-12)
                    {
                        double dot = math.dot(cross, fn) / (area2 * fnLen);
                        if (dot < minDot) return RejectNormalDot;
                    }
                }
                if (minQuality > 0.0)
                {
                    double denominator = math.lengthsq(e1) + math.lengthsq(e2) + math.lengthsq(p2 - p1);
                    if (denominator <= 1e-24) return RejectFlip;
                    double quality = 3.4641016151377544 * area2 / denominator;
                    if (quality < minQuality) return RejectSliver;
                }
            }
            return RejectNone;
        }

        // ---------------------------------------------------------------- weld links

        public bool VerticesMatchForWeld(int a, int b)
        {
            if (math.distancesq(Position[a], Position[b]) > P.WeldTolSq) return false;
            return AttributesCompatible(a, b);
        }

        /// <summary>Attribute comparison used for weld acceptance (loose seam tolerances).</summary>
        public bool AttributesCompatible(int a, int b)
        {
            if (Normal.IsCreated)
            {
                double3 na = (double3)Normal[a].xyz;
                double3 nb = (double3)Normal[b].xyz;
                double la = math.lengthsq(na), lb = math.lengthsq(nb);
                bool bothZero = la <= 1e-12 && lb <= 1e-12;
                if (!bothZero)
                {
                    if (la <= 1e-12 || lb <= 1e-12) return false;
                    double dot = math.dot(na, nb) / math.sqrt(la * lb);
                    if (dot < P.WeldNormalDotMin) return false;
                }
                if (HasTangents)
                {
                    if ((Tangent[a].w < 0f) != (Tangent[b].w < 0f)) return false;
                    double3 ta = (double3)Tangent[a].xyz;
                    double3 tb = (double3)Tangent[b].xyz;
                    double tla = math.lengthsq(ta), tlb = math.lengthsq(tb);
                    bool tangentsZero = tla <= 1e-12 && tlb <= 1e-12;
                    if (!tangentsZero)
                    {
                        if (tla <= 1e-12 || tlb <= 1e-12) return false;
                        double tdot = math.dot(ta, tb) / math.sqrt(tla * tlb);
                        if (tdot < P.WeldNormalDotMin) return false;
                    }
                }
            }
            if (HasColors)
            {
                double4 d = Color[a] - Color[b];
                if (math.dot(d, d) > P.ColorTolSq) return false;
            }
            for (int channel = 0; channel < 8; channel++)
            {
                NativeArray<float4> uv = GetUv(channel);
                if (UvDimension[channel] <= 0 || !uv.IsCreated) continue;
                double4 d = uv[a] - uv[b];
                if (math.dot(d, d) > P.UvTolSq) return false;
            }
            if (HasBones)
            {
                if (BoneCount[a] != BoneCount[b]) return false;
                int count = BoneCount[a];
                int baseA = a * BoneStride, baseB = b * BoneStride;
                for (int i = 0; i < count; i++)
                {
                    if (BoneIndex[baseA + i] != BoneIndex[baseB + i]) return false;
                    if (math.abs(BoneWeight[baseA + i] - BoneWeight[baseB + i]) > P.BoneWeightTol) return false;
                }
            }
            for (int f = 0; f < BlendShapeFrameCount; f++)
            {
                int oa = f * VertexCount + a, ob = f * VertexCount + b;
                if (math.lengthsq((double3)(DeltaVertices[oa] - DeltaVertices[ob])) > P.DeltaPosTolSq) return false;
                double dnA = math.lengthsq(DeltaNormals[oa]);
                double dnB = math.lengthsq(DeltaNormals[ob]);
                bool dnAZero = dnA <= 1e-24, dnBZero = dnB <= 1e-24;
                if (dnAZero != dnBZero) return false;
                if (!dnAZero)
                {
                    double dnLen = dnA * dnB;
                    double dn = math.dot((double3)DeltaNormals[oa], (double3)DeltaNormals[ob]) / math.sqrt(dnLen);
                    if (dn < 1.0 - P.DeltaNormalTolSq) return false;
                }
                double dtA = math.lengthsq(DeltaTangents[oa]);
                double dtB = math.lengthsq(DeltaTangents[ob]);
                bool dtAZero = dtA <= 1e-24, dtBZero = dtB <= 1e-24;
                if (dtAZero != dtBZero) return false;
                if (!dtAZero)
                {
                    double dtLen = dtA * dtB;
                    double dt = math.dot((double3)DeltaTangents[oa], (double3)DeltaTangents[ob]) / math.sqrt(dtLen);
                    if (dt < 1.0 - P.DeltaNormalTolSq) return false;
                }
            }
            return true;
        }

        public void SeedWeldCandidates()
        {
            if (!P.SmartLinks || !HasPositionBuckets) return;
            for (int v = 0; v < VertexCount; v++)
            {
                if (!Alive(v)) continue;
                int3 qv = Quantized[v];
                for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                for (int dz = -1; dz <= 1; dz++)
                {
                    int slot = FindCell(qv + new int3(dx, dy, dz));
                    if (slot < 0) continue;
                    for (int node = BucketHead[slot]; node >= 0; node = BucketVertexNext[node])
                    {
                        int u = BucketVertex[node];
                        if (u <= v || !Alive(u)) continue;
                        if (Locked[v] == 1 && Locked[u] == 1) continue;
                        if (!VerticesMatchForWeld(v, u)) continue;
                        int keep = Locked[v] != 0 ? v : (Locked[u] != 0 ? u : v);
                        int removed = keep == v ? u : v;
                        CollapseCandidate c = new CollapseCandidate
                        {
                            A = keep,
                            B = removed,
                            Cost = WeldCost(keep, removed),
                            VersionA = Version[keep],
                            VersionB = Version[removed],
                            PartnerA = -1,
                            PartnerB = -1,
                            Seq = ++NextSeq,
                            Weld = 1
                        };
                        Push(c);
                        Counters.WeldPairsCreated++;
                    }
                }
            }
        }

        private double WeldCost(int a, int b)
        {
            double4x4 q = Quadric[a] + Quadric[b];
            double3 p = Position[a]; // the survivor keeps its own position
            double cost = EvaluateQuadric(q, p);
            double edgeSq = math.lengthsq(Position[a] - Position[b]);
            return math.max(0.0, cost) + 3.0 * math.max(0.0, edgeSq - P.WeldTolSq);
        }

        // ---------------------------------------------------------------- seam pairing

        /// <summary>
        /// Finds the seam counterpart edge (partnerA, partnerB) of the boundary-edge collapse
        /// (a, b): a surviving edge on another surface whose endpoints coincide with a and b
        /// within the pairing radius. a pairs with partnerA, b with partnerB.
        /// </summary>
        public bool FindSeamPartner(int a, int b, out int partnerA, out int partnerB)
        {
            partnerA = -1;
            partnerB = -1;
            int cells = P.PairCells;
            if (!P.SmartLinks || cells <= 0 || !HasPositionBuckets) return false;
            int3 qA = Quantized[a];
            int3 qB = Quantized[b];
            double maxDist = 2.0 * cells * P.PositionTol;
            double maxDistSq = maxDist * maxDist;
            for (int dx = -cells; dx <= cells; dx++)
            for (int dy = -cells; dy <= cells; dy++)
            for (int dz = -cells; dz <= cells; dz++)
            {
                int slot = FindCell(qA + new int3(dx, dy, dz));
                if (slot < 0) continue;
                for (int node = BucketHead[slot]; node >= 0; node = BucketVertexNext[node])
                {
                    int w = BucketVertex[node];
                    if (w == a || w == b || !Alive(w)) continue;
                    if (math.distancesq(Position[a], Position[w]) > maxDistSq) continue;
                    for (int wnode = Head[w]; wnode >= 0; wnode = Next[wnode])
                    {
                        int t = wnode / 3;
                        if (TriActive[t] == 0) continue;
                        int3 tri = Triangle[t];
                        int o0, o1;
                        if (tri.x == w) { o0 = tri.y; o1 = tri.z; }
                        else if (tri.y == w) { o0 = tri.z; o1 = tri.x; }
                        else if (tri.z == w) { o0 = tri.x; o1 = tri.y; }
                        else continue;
                        bool m0 = NearCell(o0, qB, cells, a, b, w);
                        bool m1 = NearCell(o1, qB, cells, a, b, w);
                        if (m0 == m1) continue; // none or both (ambiguous)
                        int u = m0 ? o0 : o1;
                        // Quantized cells go stale once a vertex moves; require the live
                        // positions to still coincide within the pairing radius.
                        if (math.distancesq(Position[b], Position[u]) > maxDistSq) continue;
                        // Both sides collapse to one shared point; the locked side (if any)
                        // must be the survivor so its fixed position is never violated.
                        int keep2 = Locked[u] == 1 ? u : w;
                        int rem2 = keep2 == u ? w : u;
                        if (Locked[keep2] == 1 && Locked[rem2] == 1) continue;
                        if (CountSharedTriangles(w, u) != 1) continue;
                        partnerA = keep2;
                        partnerB = rem2;
                        return true;
                    }
                }
            }
            return false;
        }

        private bool NearCell(int v, int3 target, int cells, int a, int b, int w)
        {
            if (v == a || v == b || v == w || !Alive(v)) return false;
            int3 qv = Quantized[v];
            return math.abs(qv.x - target.x) <= cells && math.abs(qv.y - target.y) <= cells &&
                math.abs(qv.z - target.z) <= cells;
        }

        // ---------------------------------------------------------------- seam equivalence rings

        public void BuildSeamGroups()
        {
            if (!P.SeamSafeCollapse || !HasPositionBuckets) return;
            double tolSq = P.WeldTolSq * 4.0;
            for (int v = 0; v < VertexCount; v++)
            {
                if (!Alive(v) || IsSeamVertex[v] != 0) continue;
                int3 qv = Quantized[v];
                int tail = v;
                for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                for (int dz = -1; dz <= 1; dz++)
                {
                    int slot = FindCell(qv + new int3(dx, dy, dz));
                    if (slot < 0) continue;
                    for (int node = BucketHead[slot]; node >= 0; node = BucketVertexNext[node])
                    {
                        int u = BucketVertex[node];
                        if (u <= v || !Alive(u) || IsSeamVertex[u] != 0) continue;
                        if (math.distancesq(Position[v], Position[u]) > tolSq) continue;
                        SeamNext[tail] = u;
                        tail = u;
                        IsSeamVertex[u] = 1;
                    }
                }
                if (tail != v)
                {
                    SeamNext[tail] = v;
                    IsSeamVertex[v] = 1;
                }
            }
        }

        public bool HasSeamTwins(int v) =>
            P.SeamSafeCollapse && IsSeamVertex[v] != 0 && SeamNext[v] != v;

        public int CountLiveSeamGroup(int v)
        {
            if (!Alive(v)) return 0;
            if (IsSeamVertex[v] == 0 || SeamNext[v] == v) return 1;
            int count = 0;
            int cur = v;
            for (int guard = 0; guard < 64; guard++)
            {
                if (Alive(cur)) count++;
                cur = SeamNext[cur];
                if (cur == v || cur < 0) break;
            }
            return count;
        }

        public int GetSingleSeamTwin(int v)
        {
            if (IsSeamVertex[v] == 0 || SeamNext[v] == v) return -1;
            int found = -1;
            int cur = SeamNext[v];
            for (int guard = 0; guard < 64 && cur != v && cur >= 0; guard++)
            {
                if (Alive(cur))
                {
                    if (found >= 0) return -1;
                    found = cur;
                }
                cur = SeamNext[cur];
            }
            return found;
        }

        public bool AreSameSeamGroup(int a, int b)
        {
            if (a == b) return true;
            if (IsSeamVertex[a] == 0 || SeamNext[a] == a) return false;
            int cur = SeamNext[a];
            for (int guard = 0; guard < 64 && cur != a && cur >= 0; guard++)
            {
                if (cur == b) return true;
                cur = SeamNext[cur];
            }
            return false;
        }

        public void UnlinkFromSeamRing(int rem)
        {
            if (!P.SeamSafeCollapse || IsSeamVertex[rem] == 0) return;
            int next = SeamNext[rem];
            if (next == rem)
            {
                IsSeamVertex[rem] = 0;
                return;
            }
            int prev = rem;
            int cur = next;
            for (int guard = 0; guard < 64 && cur != rem && cur >= 0; guard++)
            {
                prev = cur;
                cur = SeamNext[cur];
            }
            if (cur == rem && prev != rem)
            {
                SeamNext[prev] = next;
                if (SeamNext[next] == next) IsSeamVertex[next] = 0;
            }
            SeamNext[rem] = rem;
            IsSeamVertex[rem] = 0;
        }
    }
}
