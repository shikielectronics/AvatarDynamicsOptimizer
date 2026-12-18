using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace SHIKI.AvatarOptimization.Decimation
{
    /// <summary>
    /// Collapse-loop half of the working context: heap, candidate creation (including seam
    /// pairing), merge application, pause/resume of welded bone-boundary vertices, setup and
    /// the chunked execution entry point. Runs entirely inside one Burst job over flat arrays.
    /// </summary>
    internal partial struct ReductionContext
    {
        // ---------------------------------------------------------------- heap

        public int Compare(in CollapseCandidate a, in CollapseCandidate b)
        {
            int c = a.Cost.CompareTo(b.Cost);
            if (c != 0) return c;
            c = a.A - b.A;
            if (c != 0) return c;
            c = a.B - b.B;
            if (c != 0) return c;
            return a.Seq - b.Seq;
        }

        public void Push(CollapseCandidate c)
        {
            if (Heap.Length >= HeapCompactThreshold)
            {
                CompactHeap();
                int growth = Heap.Length >> 1;
                if (growth < 1024) growth = 1024;
                long nextThreshold = (long)Heap.Length + growth;
                if (nextThreshold < 4096L) nextThreshold = 4096L;
                if (nextThreshold > int.MaxValue) nextThreshold = int.MaxValue;
                HeapCompactThreshold = (int)nextThreshold;
            }
            int i = Heap.Length;
            Heap.Add(c);
            Counters.HeapPushes++;
            if (Heap.Length > Counters.HeapEntriesPeak) Counters.HeapEntriesPeak = Heap.Length;
            while (i > 0)
            {
                int parent = (i - 1) >> 1;
                if (Compare(Heap[parent], c) <= 0) break;
                Heap[i] = Heap[parent];
                i = parent;
            }
            Heap[i] = c;
        }

        public CollapseCandidate Pop()
        {
            CollapseCandidate result = Heap[0];
            Counters.HeapPops++;
            int last = Heap.Length - 1;
            CollapseCandidate tail = Heap[last];
            Heap[0] = tail;
            Heap.RemoveAtSwapBack(last);
            int count = Heap.Length;
            if (count <= 1) return result;
            int i = 0;
            while (true)
            {
                int left = i * 2 + 1;
                if (left >= count) break;
                int right = left + 1;
                int child = right < count && Compare(Heap[right], Heap[left]) < 0 ? right : left;
                if (Compare(tail, Heap[child]) <= 0) break;
                Heap[i] = Heap[child];
                i = child;
            }
            Heap[i] = tail;
            return result;
        }

        public bool IsCurrent(in CollapseCandidate c) =>
            Alive(c.A) && Alive(c.B) && Version[c.A] == c.VersionA && Version[c.B] == c.VersionB;

        public void CompactHeap()
        {
            int write = 0;
            int count = Heap.Length;
            for (int read = 0; read < count; read++)
            {
                CollapseCandidate c = Heap[read];
                if (!IsCurrent(c)) continue;
                if (Locked[c.A] == 1 && Locked[c.B] == 1) continue;
                Heap[write++] = c;
            }
            Heap.Length = write;
            for (int parent = (write >> 1) - 1; parent >= 0; parent--) SiftDown(parent);
            Counters.HeapRebuilds++;
        }

        private void SiftDown(int index)
        {
            int count = Heap.Length;
            CollapseCandidate item = Heap[index];
            int i = index;
            while (true)
            {
                int left = i * 2 + 1;
                if (left >= count) break;
                int right = left + 1;
                int child = right < count && Compare(Heap[right], Heap[left]) < 0 ? right : left;
                if (Compare(item, Heap[child]) <= 0) break;
                Heap[i] = Heap[child];
                i = child;
            }
            Heap[i] = item;
        }

        // ---------------------------------------------------------------- setup

        public void Setup()
        {
            BuildQuadrics(ref AreaSum, ref Degree);
            BuildBoundaryAndLocks();
            BuildSeamGroups();
            SeedWeldCandidates();
            SeedInitialCandidates();
        }

        /// <summary>
        /// Boundary tangent-plane quadrics, boundary/bone-border locks. Plane weights are
        /// BoundaryMul * (edge length in normalised space)^2, the same unit as the face quadrics
        /// (plane weight = 2*area), so the penalty is proportional to edge length / area rather
        /// than dominating the metric by orders of magnitude.
        /// </summary>
        private void BuildBoundaryAndLocks()
        {
            bool boneLocks = P.LockBoneBorders && HasBones;
            ref NeighborBuffer nb = ref ScratchA;
            for (int u = 0; u < VertexCount; u++)
            {
                if (!Alive(u)) continue;
                if (PrepareMerge(u, -1, ref nb) < 0) continue;
                for (int i = 0; i < nb.Length; i++)
                {
                    int v = nb.Get(i);
                    int shared = nb.GetCount(i);
                    if (shared == 0) continue;
                    if (shared == 1 && u < v)
                    {
                        if (P.LockBoundary) { Locked[u] = 1; Locked[v] = 1; }
                        if (P.BoundaryMul > 0.0)
                        {
                            int face = FindSharedFace(u, v);
                            if (face >= 0)
                            {
                                double3 pe = Position[v] - Position[u];
                                double3 fn = (double3)FaceNormal[face];
                                double3 n = math.cross(pe, fn);
                                double nl = math.length(n);
                                double edgeLenSq = math.lengthsq(pe);
                                if (nl > 1e-16 && edgeLenSq > 1e-24)
                                {
                                    n = n / nl;
                                    double d = -math.dot(n, Position[u]);
                                    double weight = P.BoundaryMul * edgeLenSq;
                                    AddPlaneQuadric(u, n, d, weight);
                                    AddPlaneQuadric(v, n, d, weight);
                                }
                            }
                        }
                    }
                    if (boneLocks && DominantBone[u] >= 0 && DominantBone[v] >= 0 &&
                        DominantBone[u] != DominantBone[v] &&
                        DominantBone[u] < BoneLimit && DominantBone[v] < BoneLimit &&
                        DominantStrength[u] >= P.DominantBoneMin &&
                        DominantStrength[v] >= P.DominantBoneMin)
                    {
                        Locked[u] = 1;
                        Locked[v] = 1;
                    }
                }
            }
        }

        private int FindSharedFace(int a, int b)
        {
            for (int node = Head[a]; node >= 0; node = Next[node])
            {
                int t = node / 3;
                if (TriActive[t] == 0) continue;
                int3 tri = Triangle[t];
                if (tri.x != a && tri.y != a && tri.z != a) continue;
                if (tri.x == b || tri.y == b || tri.z == b) return t;
            }
            return -1;
        }

        private void SeedInitialCandidates()
        {
            ref NeighborBuffer list = ref ScratchA;
            ref NeighborBuffer inner = ref ScratchB;
            for (int u = 0; u < VertexCount; u++)
            {
                if (!Alive(u)) continue;
                if (PrepareMerge(u, -1, ref list) < 0) continue;
                RefreshIds.Clear();
                for (int i = 0; i < list.Length; i++)
                    if (list.Get(i) > u) RefreshIds.Add(list.Get(i));
                for (int i = 0; i < RefreshIds.Length; i++)
                    if (MakeCandidate(u, RefreshIds[i], 0, ref inner, out CollapseCandidate c)) Push(c);
            }
        }

        // ---------------------------------------------------------------- candidates

        /// <summary>
        /// Build a collapse candidate for edge (u, v). Solves the optimal placement, validates
        /// it with fallbacks, and when the edge is a boundary edge it looks for a seam
        /// counterpart so both sides collapse together. Retries > 0 bias the placement so a
        /// rejected edge comes back with a different point instead of being dropped forever.
        /// </summary>
        public bool MakeCandidate(int u, int v, int retries, ref NeighborBuffer nb, out CollapseCandidate cand)
        {
            cand = default;
            cand.PartnerA = -1;
            cand.PartnerB = -1;
            if (u == v || !Alive(u) || !Alive(v)) return false;
            bool lu = Locked[u] != 0, lv = Locked[v] != 0;
            if (lu && lv) { Counters.RejectedLocked++; return false; }

            if (P.SeamSafeCollapse)
            {
                bool seamU = HasSeamTwins(u);
                bool seamV = HasSeamTwins(v);
                if (seamU || seamV)
                    return MakeSeamSafeCandidate(u, v, seamU, seamV, lu, lv, retries, ref nb, out cand);
            }

            int keep = lu ? u : (lv ? v : u);
            int rem = keep == u ? v : u;
            int reduction = PrepareMerge(keep, rem, ref nb);
            if (reduction < 0) return false;
            double3 pa = Position[keep];
            double3 pb = Position[rem];
            double4x4 q = Quadric[keep] + Quadric[rem];
            double3 p;
            if (Locked[keep] != 0) p = pa;
            else if (!TryPlace(q, pa, pb, keep, rem, retries, out p))
            {
                Counters.RejectedNoPlacement++;
                return false;
            }
            double cost = EvaluateQuadric(q, p);
            if (!IsFiniteDouble(cost)) return false;
            cost = (math.max(0.0, cost) + AttributePenalty(keep, rem)) * GetEdgeImportance(keep, rem);

            if (reduction == 1 && P.SmartLinks && P.PairCells > 0 && Locked[keep] == 0 &&
                FindSeamPartner(keep, rem, out int partnerA, out int partnerB))
            {
                double4x4 qp = Quadric[partnerA] + Quadric[partnerB];
                double4x4 qsum = q + qp;
                if (TryPairedPlacement(qsum, pa, pb, keep, rem, partnerA, partnerB, retries, out double3 pp))
                {
                    double pairedCost = EvaluateQuadric(qsum, pp);
                    if (!IsFiniteDouble(pairedCost))
                    {
                        Counters.RejectedPairedPlacement++;
                        return false;
                    }
                    p = pp;
                    cost = math.max(0.0, pairedCost) +
                        AttributePenalty(keep, rem) + AttributePenalty(partnerA, partnerB);
                    cand.PartnerA = partnerA;
                    cand.PartnerB = partnerB;
                    cand.PartnerVersionA = Version[partnerA];
                    cand.PartnerVersionB = Version[partnerB];
                    Counters.PairedCandidatesCreated++;
                }
                else
                {
                    Counters.RejectedPairedPlacement++;
                    return false;
                }
            }

            cand.A = keep;
            cand.B = rem;
            cand.Cost = cost;
            cand.Position = p;
            cand.VersionA = Version[keep];
            cand.VersionB = Version[rem];
            cand.Retries = retries;
            cand.Seq = ++NextSeq;
            cand.Weld = 0;
            return true;
        }

        /// <summary>
        /// Position-equivalence seam-safe candidate builder:
        /// - Interior-to-seam collapses anchor onto the seam vertex so coincident twins never drift.
        /// - Seam-to-seam collapses synchronize coincident twin pairs with identical (p, t) and
        ///   never fall back to an unpaired collapse that would open a crack.
        /// </summary>
        private bool MakeSeamSafeCandidate(int u, int v, bool seamU, bool seamV, bool lu, bool lv,
            int retries, ref NeighborBuffer nb, out CollapseCandidate cand)
        {
            cand = default;
            cand.PartnerA = -1;
            cand.PartnerB = -1;

            // Rule 1: One endpoint is on a seam, the other is interior -> collapse interior onto seam anchor.
            if (seamU != seamV)
            {
                int keep = seamU ? u : v;
                int rem = seamU ? v : u;
                if (Locked[rem] != 0)
                {
                    Counters.RejectedLocked++;
                    return false;
                }
                int reduction = PrepareMerge(keep, rem, ref nb);
                if (reduction < 0) return false;
                double3 p = Position[keep];
                if (!IsFinite3(p) || ValidateMerge(keep, rem, p) != RejectNone)
                {
                    Counters.RejectedNoPlacement++;
                    return false;
                }
                double4x4 q = Quadric[keep] + Quadric[rem];
                double cost = EvaluateQuadric(q, p);
                if (!IsFiniteDouble(cost)) return false;
                cost = math.max(0.0, cost) + AttributePenalty(keep, rem);

                cand.A = keep;
                cand.B = rem;
                cand.Cost = cost;
                cand.Position = p;
                cand.VersionA = Version[keep];
                cand.VersionB = Version[rem];
                cand.Retries = retries;
                cand.Seq = ++NextSeq;
                cand.Weld = 0;
                return true;
            }

            // Rule 2: Both endpoints are seam vertices.
            if (AreSameSeamGroup(u, v)) return false;
            int shared = PrepareMerge(u, v, ref nb);
            if (shared != 1) return false; // Never collapse an interior chord bridging two seams unpaired.

            int countU = CountLiveSeamGroup(u);
            int countV = CountLiveSeamGroup(v);
            if (countU > 2 && countV > 2) return false; // 3-way+ seam edge: keep intact.

            int keep1, rem1, partnerA, partnerB;
            bool lockKeep;

            if (countU == 2 && countV == 2)
            {
                int twinU = GetSingleSeamTwin(u);
                int twinV = GetSingleSeamTwin(v);
                if (twinU < 0 || twinV < 0 || twinU == twinV ||
                    twinU == v || twinV == u ||
                    CountSharedTriangles(twinU, twinV) != 1)
                {
                    Counters.RejectedPairedPlacement++;
                    return false;
                }

                bool lockSideU = lu || Locked[twinU] != 0;
                bool lockSideV = lv || Locked[twinV] != 0;
                if (lockSideU && lockSideV)
                {
                    Counters.RejectedLocked++;
                    return false;
                }

                if (lockSideV)
                {
                    keep1 = v; rem1 = u;
                    partnerA = twinV; partnerB = twinU;
                    lockKeep = true;
                }
                else
                {
                    keep1 = u; rem1 = v;
                    partnerA = twinU; partnerB = twinV;
                    lockKeep = lockSideU;
                }
            }
            else
            {
                // One endpoint is a 3-way+ seam corner (count > 2), the other is a 2-way seam vertex.
                // Anchor onto the corner so all >= 3 corner twins remain coincident.
                int junc = countU > 2 ? u : v;
                int pairEnd = countU > 2 ? v : u;
                int twinPairEnd = GetSingleSeamTwin(pairEnd);
                if (twinPairEnd < 0 || Locked[pairEnd] != 0 || Locked[twinPairEnd] != 0)
                {
                    Counters.RejectedPairedPlacement++;
                    return false;
                }

                int matchedJunc = -1;
                int cur = SeamNext[junc];
                for (int guard = 0; guard < 64 && cur != junc && cur >= 0; guard++)
                {
                    if (Alive(cur) && cur != twinPairEnd && CountSharedTriangles(cur, twinPairEnd) == 1)
                    {
                        if (matchedJunc >= 0) { matchedJunc = -2; break; }
                        matchedJunc = cur;
                    }
                    cur = SeamNext[cur];
                }
                if (matchedJunc < 0)
                {
                    Counters.RejectedPairedPlacement++;
                    return false;
                }

                keep1 = junc; rem1 = pairEnd;
                partnerA = matchedJunc; partnerB = twinPairEnd;
                lockKeep = true;
            }

            if (!CollapsePairsAreIndependent(keep1, rem1, partnerA, partnerB))
            {
                Counters.RejectedPairedPlacement++;
                return false;
            }

            double3 pa = Position[keep1];
            double3 pb = Position[rem1];
            double4x4 qsum = Quadric[keep1] + Quadric[rem1] + Quadric[partnerA] + Quadric[partnerB];
            double3 pos;
            if (lockKeep)
            {
                pos = pa;
                if (!IsFinite3(pos) ||
                    ValidateMerge(keep1, rem1, pos) != RejectNone ||
                    ValidateMerge(partnerA, partnerB, pos) != RejectNone)
                {
                    Counters.RejectedPairedPlacement++;
                    return false;
                }
            }
            else if (!TryPairedPlacement(qsum, pa, pb, keep1, rem1, partnerA, partnerB, retries, out pos))
            {
                Counters.RejectedPairedPlacement++;
                return false;
            }

            double pairedCost = EvaluateQuadric(qsum, pos);
            if (!IsFiniteDouble(pairedCost))
            {
                Counters.RejectedPairedPlacement++;
                return false;
            }

            cand.A = keep1;
            cand.B = rem1;
            double pairImp = math.max(GetEdgeImportance(keep1, rem1), GetEdgeImportance(partnerA, partnerB));
            cand.Cost = (math.max(0.0, pairedCost) +
                AttributePenalty(keep1, rem1) + AttributePenalty(partnerA, partnerB)) * pairImp;
            cand.Position = pos;
            cand.VersionA = Version[keep1];
            cand.VersionB = Version[rem1];
            cand.PartnerA = partnerA;
            cand.PartnerB = partnerB;
            cand.PartnerVersionA = Version[partnerA];
            cand.PartnerVersionB = Version[partnerB];
            cand.Retries = retries;
            cand.Seq = ++NextSeq;
            cand.Weld = 0;
            Counters.PairedCandidatesCreated++;
            return true;
        }

        private bool TryPlace(double4x4 q, double3 pa, double3 pb, int keep, int rem, int retries, out double3 p)
        {
            SolvePlacement(q, pa, pb, retries, out double3 preferred, out _);
            p = default;
            double bestCost = double.MaxValue;
            bool found = false;
            if (IsFinite3(preferred) && ValidateMerge(keep, rem, preferred) == RejectNone)
            {
                bestCost = EvaluateQuadric(q, preferred);
                if (IsFiniteDouble(bestCost))
                {
                    p = preferred;
                    return true;
                }
            }

            double3 edge = pb - pa;
            // Sample the complete edge as a reliable fallback when the unconstrained optimum
            // is rejected by either endpoint fan. Choose the lowest valid QEM placement.
            for (int sample = 0; sample <= 10; sample++)
            {
                double t = sample * 0.1;
                double3 candidate = pa + edge * t;
                if (ValidateMerge(keep, rem, candidate) != RejectNone) continue;
                double cost = EvaluateQuadric(q, candidate);
                if (!IsFiniteDouble(cost) || (found && cost >= bestCost)) continue;
                bestCost = cost;
                p = candidate;
                found = true;
            }
            return found;
        }

        private bool TryPairedPlacement(double4x4 qsum, double3 pa, double3 pb, int keep, int rem,
            int partnerA, int partnerB, int retries, out double3 p)
        {
            bool ka = Locked[partnerA] != 0;
            bool kb = Locked[partnerB] != 0;
            if (ka && kb)
            {
                p = default;
                return false;
            }
            if (ka) p = Position[partnerA];
            else if (kb) p = Position[partnerB];
            else SolvePlacement(qsum, pa, pb, retries, out p, out _);

            if (IsFinite3(p) && ValidateMerge(keep, rem, p) == RejectNone &&
                ValidateMerge(partnerA, partnerB, p) == RejectNone) return true;
            if (ka || kb) return false;

            double3 edge = pb - pa;
            double bestCost = double.MaxValue;
            bool found = false;
            for (int sample = 0; sample <= 10; sample++)
            {
                double3 candidate = pa + edge * (sample * 0.1);
                if (ValidateMerge(keep, rem, candidate) != RejectNone ||
                    ValidateMerge(partnerA, partnerB, candidate) != RejectNone) continue;
                double cost = EvaluateQuadric(qsum, candidate);
                if (!IsFiniteDouble(cost) || (found && cost >= bestCost)) continue;
                bestCost = cost;
                p = candidate;
                found = true;
            }
            return found;
        }

        // ---------------------------------------------------------------- merge application

        /// <summary>
        /// Applies one vertex merge: rem loses its identity, keep takes position p. Attribute
        /// streams are interpolated with the keep-side barycentric weight t (1 == keep's own
        /// values).
        /// </summary>
        public bool ApplyMerge(int keep, int rem, double3 p, bool weld,
            ref NeighborBuffer listBuf, ref NeighborBuffer makeBuf)
        {
            return ApplyMerge(keep, rem, p, weld, ref listBuf, ref makeBuf,
                default(DecimationCollapseTraceWriter), pairedCandidate: false);
        }

        private bool ApplyMerge(int keep, int rem, double3 p, bool weld,
            ref NeighborBuffer listBuf, ref NeighborBuffer makeBuf,
            DecimationCollapseTraceWriter trace, bool pairedCandidate)
        {
            if (!Alive(keep) || !Alive(rem) || keep == rem) return false;
            if (Locked[keep] != 0 && Locked[rem] != 0) return false;
            if (Locked[keep] != 0) p = Position[keep];
            else if (Locked[rem] != 0) p = Position[rem];

            ApplyMergeCore(keep, rem, p, weld, trace, pairedCandidate);
            RefreshCandidates(keep, ref listBuf, ref makeBuf);
            ResumePaused(keep, ref listBuf, ref makeBuf, trace);
            return true;
        }

        /// <summary>
        /// Commits a merge after all endpoints and placements have been validated. Paired seam
        /// collapses call this twice only after both sides passed validation, then refresh once.
        /// </summary>
        private void ApplyMergeCore(int keep, int rem, double3 p, bool weld,
            DecimationCollapseTraceWriter trace, bool pairedCandidate)
        {
            double3 pk = Position[keep];
            double3 pr = Position[rem];
            double3 axis = pk - pr;
            double axisLenSq = math.lengthsq(axis);
            double t = axisLenSq > 1e-24 ? math.clamp(math.dot(p - pr, axis) / axisLenSq, 0.0, 1.0) : 1.0;
            ApplyMergeCoreWithT(keep, rem, p, t, weld, trace, pairedCandidate);
        }

        private void ApplyMergeCoreWithT(int keep, int rem, double3 p, double t, bool weld,
            DecimationCollapseTraceWriter trace, bool pairedCandidate)
        {
            Quadric[keep] = Quadric[keep] + Quadric[rem];
            if (HasVertexImportance && VertexImportance.IsCreated && keep < VertexImportance.Length && rem < VertexImportance.Length)
                VertexImportance[keep] = math.max(VertexImportance[keep], VertexImportance[rem]);
            bool remWasWelded = WasWelded[rem] != 0;
            MergeAttributes(keep, rem, p, t, pairedCandidate);

            for (int node = Head[rem]; node >= 0;)
            {
                int next = Next[node];
                int tIdx = node / 3;
                if (TriActive[tIdx] != 0)
                {
                    int3 tri = Triangle[tIdx];
                    int corner = tri.x == rem ? 0 : (tri.y == rem ? 1 : (tri.z == rem ? 2 : -1));
                    if (corner >= 0)
                    {
                        bool hasKeep = tri.x == keep || tri.y == keep || tri.z == keep;
                        if (hasKeep)
                        {
                            TriActive[tIdx] = 0;
                            TriCount--;
                        }
                        else
                        {
                            int3 rewired = tri;
                            if (corner == 0) rewired.x = keep;
                            else if (corner == 1) rewired.y = keep;
                            else rewired.z = keep;
                            Triangle[tIdx] = rewired;
                            UpdateFaceNormal(tIdx, rewired);
                            Next[node] = Head[keep];
                            Head[keep] = node;
                        }
                    }
                }
                node = next;
            }
            Head[rem] = -1;

            // Move the pause chain of rem onto keep so paused twins keep a live donor source.
            for (int pv = PauseHead[rem]; pv >= 0;)
            {
                int nextPaused = PauseNext[pv];
                PauseNext[pv] = PauseHead[keep];
                PauseHead[keep] = pv;
                pv = nextPaused;
            }
            PauseHead[rem] = -1;

            UnlinkFromSeamRing(rem);
            VertexActive[rem] = 0;
            ActiveVertexCount--;
            Version[keep]++;
            Version[rem]++;
            if (remWasWelded) WasWelded[keep] = 1;
            if (weld) WasWelded[keep] = 1;

            if (weld) Counters.Welds++;
            else if (!P.SeamSafeCollapse && HasBones && remWasWelded && Locked[rem] == 0)
            {
                // A welded (two-region) vertex merged into a live vertex: its own skin weights
                // would be lost over the whole shared region. Park it; a later collapse of the
                // keeper hands a triangle back so the weights survive (ENG3 region fix).
                PauseNext[rem] = PauseHead[keep];
                PauseHead[keep] = rem;
                Counters.PausedMerges++;
            }

            trace.RecordMerge(keep, rem, weld, pairedCandidate);
        }

        private void UpdateFaceNormal(int tIdx, int3 tri)
        {
            double3 pa = Position[tri.x];
            double3 cross = math.cross(Position[tri.y] - pa, Position[tri.z] - pa);
            double len = math.length(cross);
            FaceNormal[tIdx] = len > 1e-24 ? (float3)(cross / len) : float3.zero;
        }

        private void RefreshCandidates(int keep, ref NeighborBuffer listBuf, ref NeighborBuffer makeBuf)
        {
            if (PrepareMerge(keep, -1, ref listBuf) < 0) return;
            RefreshIds.Clear();
            for (int i = 0; i < listBuf.Length; i++) RefreshIds.Add(listBuf.Get(i));
            for (int i = 0; i < RefreshIds.Length; i++)
            {
                int v = RefreshIds[i];
                if (!Alive(v) || v == keep) continue;
                if (MakeCandidate(keep, v, 0, ref makeBuf, out CollapseCandidate c)) Push(c);
            }
        }

        private void ResumePaused(int keeper, ref NeighborBuffer listBuf, ref NeighborBuffer makeBuf,
            DecimationCollapseTraceWriter trace)
        {
            int prev = -1;
            int node = PauseHead[keeper];
            while (node >= 0)
            {
                int pv = node;
                int nextPaused = PauseNext[pv];
                if (Locked[pv] == 0 && Alive(keeper) &&
                    TryResumeVertex(pv, keeper, ref listBuf, ref makeBuf, trace,
                        out int donorNode, out int donorNext, out int donorPrev))
                {
                    // unlink pause entry
                    if (prev < 0) PauseHead[keeper] = nextPaused;
                    else PauseNext[prev] = nextPaused;
                    Counters.ResumedVertices++;
                    node = nextPaused;
                    continue;
                }
                prev = pv;
                node = nextPaused;
            }
        }

        private bool TryResumeVertex(int vertex, int keeper, ref NeighborBuffer listBuf,
            ref NeighborBuffer makeBuf, DecimationCollapseTraceWriter trace,
            out int donorNode, out int donorNext, out int donorPrev)
        {
            donorNode = -1; donorNext = -1; donorPrev = -1;
            int prev = -1;
            for (int node = Head[keeper]; node >= 0;)
            {
                int next = Next[node];
                int tIdx = node / 3;
                if (TriActive[tIdx] != 0)
                {
                    int3 tri = Triangle[tIdx];
                    int corner = tri.x == keeper ? 0 : (tri.y == keeper ? 1 : (tri.z == keeper ? 2 : -1));
                    if (corner >= 0)
                    {
                        int o0 = corner == 0 ? tri.y : (corner == 1 ? tri.z : tri.x);
                        int o1 = corner == 0 ? tri.z : (corner == 1 ? tri.x : tri.y);
                        if (o0 != o1 && o0 != vertex && o1 != vertex && Alive(o0) && Alive(o1) &&
                            CountSharedTriangles(o0, o1) >= 2)
                        {
                            int3 rewired = tri;
                            if (corner == 0) rewired.x = vertex;
                            else if (corner == 1) rewired.y = vertex;
                            else rewired.z = vertex;
                            Position[vertex] = Position[keeper];
                            CopyResumeAttributes(vertex, keeper);
                            // The bucket updater ignores inactive vertices. Reactivate here so
                            // the parked vertex is moved from its old cell before it is queried.
                            VertexActive[vertex] = 1;
                            UpdatePositionBucket(vertex);
                            Triangle[tIdx] = rewired;
                            UpdateFaceNormal(tIdx, rewired);
                            if (prev >= 0) Next[prev] = next;
                            else Head[keeper] = next;
                            Next[node] = Head[vertex];
                            Head[vertex] = node;
                            ActiveVertexCount++;
                            Version[vertex]++;
                            Version[keeper]++;
                            // tIdx is the stable flattened source-face slot assigned in ReadInto.
                            // Triangle corner IDs are copied before the current rewire; earlier
                            // collapses may already have changed this slot's topology.
                            trace.RecordResume(keeper, vertex, tIdx, corner, tri.x, tri.y, tri.z);
                            donorNode = node; donorNext = next; donorPrev = prev;
                            RefreshCandidates(keeper, ref listBuf, ref makeBuf);
                            RefreshCandidates(vertex, ref listBuf, ref makeBuf);
                            return true;
                        }
                    }
                }
                prev = node;
                node = next;
            }
            return false;
        }

        private void CopyResumeAttributes(int vertex, int keeper)
        {
            Normal[vertex] = Normal[keeper];
            if (HasTangents) Tangent[vertex] = Tangent[keeper];
            if (HasColors) Color[vertex] = Color[keeper];
            for (int channel = 0; channel < 8; channel++)
            {
                if (UvDimension[channel] <= 0) continue;
                NativeArray<float4> uv = GetUv(channel);
                if (uv.IsCreated) uv[vertex] = uv[keeper];
            }
            Quadric[vertex] = Quadric[keeper];
            for (int frame = 0; frame < BlendShapeFrameCount; frame++)
            {
                int offset = frame * VertexCount;
                DeltaVertices[offset + vertex] = DeltaVertices[offset + keeper];
                DeltaNormals[offset + vertex] = DeltaNormals[offset + keeper];
                DeltaTangents[offset + vertex] = DeltaTangents[offset + keeper];
            }
        }

        // ---------------------------------------------------------------- attributes

        private void MergeAttributes(int keep, int rem, double3 p, double t, bool pairedCandidate)
        {
            bool useBaryUv = false;
            int3 baryTri = default;
            double3 baryW = default;
            if (P.UseBarycentricUv && !pairedCandidate)
            {
                double3 edgePoint = math.lerp(Position[rem], Position[keep], t);
                if (math.distancesq(p, edgePoint) > 1e-16)
                    useBaryUv = TryFindBarycentricTriangle(keep, rem, p, out baryTri, out baryW);
            }

            Position[keep] = p;
            UpdatePositionBucket(keep);
            if (Normal.IsCreated)
            {
                double3 n = math.lerp((double3)Normal[rem].xyz, (double3)Normal[keep].xyz, t);
                double len = math.length(n);
                if (len > 1e-12) Normal[keep] = new float4((float3)(n / len), Normal[keep].w);
            }
            if (HasTangents)
            {
                float4 ta = Tangent[keep];
                float4 tb = Tangent[rem];
                double4 tv = math.lerp((double4)tb, (double4)ta, t);
                double3 tangent = new double3(tv.x, tv.y, tv.z);
                double tLen = math.length(tangent);
                if (tLen > 1e-12) tangent = tangent / tLen;
                if (Normal.IsCreated && tLen > 1e-12)
                {
                    double3 n = (double3)Normal[keep].xyz;
                    tangent = tangent - n * math.dot(n, tangent);
                    double tl = math.length(tangent);
                    if (tl > 1e-12) tangent = tangent / tl;
                }
                float w = ta.w == tb.w ? ta.w : (t >= 0.5f ? ta.w : tb.w);
                if (w == 0f) w = 1f;
                Tangent[keep] = new float4((float3)tangent, w);
            }
            if (HasColors) Color[keep] = math.lerp(Color[rem], Color[keep], (float)t);
            for (int channel = 0; channel < 8; channel++)
            {
                if (UvDimension[channel] <= 0) continue;
                NativeArray<float4> uv = GetUv(channel);
                if (!uv.IsCreated) continue;
                if (useBaryUv)
                {
                    float4 u0 = uv[baryTri.x];
                    float4 u1 = uv[baryTri.y];
                    float4 u2 = uv[baryTri.z];
                    uv[keep] = (float)baryW.x * u0 + (float)baryW.y * u1 + (float)baryW.z * u2;
                }
                else
                {
                    uv[keep] = math.lerp(uv[rem], uv[keep], (float)t);
                }
            }
            if (HasBones) MergeBones(keep, rem, t);
            for (int f = 0; f < BlendShapeFrameCount; f++)
            {
                int offset = f * VertexCount;
                DeltaVertices[offset + keep] =
                    math.lerp(DeltaVertices[offset + rem], DeltaVertices[offset + keep], (float)t);
                DeltaNormals[offset + keep] =
                    math.lerp(DeltaNormals[offset + rem], DeltaNormals[offset + keep], (float)t);
                DeltaTangents[offset + keep] =
                    math.lerp(DeltaTangents[offset + rem], DeltaTangents[offset + keep], (float)t);
            }
        }

        private bool TryFindBarycentricTriangle(int keep, int rem, double3 p, out int3 bestTri, out double3 bestW)
        {
            bestTri = default;
            bestW = default;
            double bestDistSq = double.MaxValue;
            bool found = false;
            ScanBarycentricFan(keep, keep, rem, p, ref bestTri, ref bestW, ref bestDistSq, ref found);
            ScanBarycentricFan(rem, keep, rem, p, ref bestTri, ref bestW, ref bestDistSq, ref found);
            return found;
        }

        private void ScanBarycentricFan(int vertex, int keep, int rem, double3 p,
            ref int3 bestTri, ref double3 bestW, ref double bestDistSq, ref bool found)
        {
            for (int node = Head[vertex]; node >= 0; node = Next[node])
            {
                int tIdx = node / 3;
                if (TriActive[tIdx] == 0) continue;
                int3 tri = Triangle[tIdx];
                bool hasK = tri.x == keep || tri.y == keep || tri.z == keep;
                bool hasR = tri.x == rem || tri.y == rem || tri.z == rem;
                if (hasK && hasR) continue;

                double3 a = Position[tri.x];
                double3 b = Position[tri.y];
                double3 c = Position[tri.z];
                double3 v0 = b - a;
                double3 v1 = c - a;
                double3 v2 = p - a;
                double d00 = math.dot(v0, v0);
                double d01 = math.dot(v0, v1);
                double d11 = math.dot(v1, v1);
                double denom = d00 * d11 - d01 * d01;
                if (math.abs(denom) <= 1e-24) continue;

                double d20 = math.dot(v2, v0);
                double d21 = math.dot(v2, v1);
                double w1 = (d11 * d20 - d01 * d21) / denom;
                double w2 = (d00 * d21 - d01 * d20) / denom;
                double w0 = 1.0 - w1 - w2;
                if (w0 < -0.05 || w1 < -0.05 || w2 < -0.05) continue;

                w0 = math.max(0.0, w0);
                w1 = math.max(0.0, w1);
                w2 = math.max(0.0, w2);
                double sum = w0 + w1 + w2;
                if (sum <= 1e-18) continue;
                w0 /= sum; w1 /= sum; w2 /= sum;

                double3 proj = a * w0 + b * w1 + c * w2;
                double distSq = math.distancesq(p, proj);
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    bestTri = tri;
                    bestW = new double3(w0, w1, w2);
                    found = true;
                }
            }
        }

        private void MergeBones(int keep, int rem, double t)
        {
            BoneIndexScratch.Clear();
            BoneWeightScratch.Clear();
            AddBoneSide(rem, (float)(1.0 - t));
            AddBoneSide(keep, (float)t);
            int count = BoneIndexScratch.Length;
            int limit = math.min(math.min(P.MaxInfluences, count), BoneStride);
            int baseKeep = keep * BoneStride;
            if (limit <= 0 || count <= 0)
            {
                BoneCount[keep] = 0;
                return;
            }
            for (int i = 0; i < limit; i++)
            {
                int best = i;
                for (int j = i + 1; j < count; j++)
                    if (BoneWeightScratch[j] > BoneWeightScratch[best]) best = j;
                int ti = BoneIndexScratch[i];
                BoneIndexScratch[i] = BoneIndexScratch[best];
                BoneIndexScratch[best] = ti;
                float tw = BoneWeightScratch[i];
                BoneWeightScratch[i] = BoneWeightScratch[best];
                BoneWeightScratch[best] = tw;
            }
            float total = 0f;
            for (int i = 0; i < limit; i++) total += BoneWeightScratch[i];
            if (total <= 1e-20f)
            {
                BoneCount[keep] = 0;
                return;
            }
            for (int i = 0; i < limit; i++)
            {
                BoneIndex[baseKeep + i] = BoneIndexScratch[i];
                BoneWeight[baseKeep + i] = BoneWeightScratch[i] / total;
            }
            for (int i = limit; i < BoneStride; i++)
            {
                BoneIndex[baseKeep + i] = 0f;
                BoneWeight[baseKeep + i] = 0f;
            }
            BoneCount[keep] = limit;
        }

        private void AddBoneSide(int vertex, float factor)
        {
            if (factor <= 0f) return;
            int count = BoneCount[vertex];
            int baseIndex = vertex * BoneStride;
            for (int i = 0; i < count; i++)
            {
                int bone = (int)BoneIndex[baseIndex + i];
                float weight = BoneWeight[baseIndex + i] * factor;
                int found = -1;
                for (int j = 0; j < BoneIndexScratch.Length; j++)
                    if (BoneIndexScratch[j] == bone) { found = j; break; }
                if (found >= 0) BoneWeightScratch[found] += weight;
                else
                {
                    BoneIndexScratch.Add(bone);
                    BoneWeightScratch.Add(weight);
                }
            }
        }

        // ---------------------------------------------------------------- chunk loop

        public void ExecuteChunk(ref ReductionBudget budget) =>
            ExecuteChunk(ref budget, default(DecimationCollapseTraceWriter));

        public void ExecuteChunk(ref ReductionBudget budget, DecimationCollapseTraceWriter trace)
        {
            if (TriCount <= TargetTriangles) { Stalled = 0; return; } // nothing to do; skip all setup cost
            if (!SetupDone)
            {
                Setup();
                SetupDone = true;
            }
            while (budget.CollapseBudget > 0 && TriCount > TargetTriangles)
            {
                if (Heap.Length == 0)
                {
                    int remaining = TriCount - TargetTriangles;
                    if (Deferred.Length > 0 && remaining != LastRemainingWithDeferred)
                    {
                        LastRemainingWithDeferred = remaining;
                        for (int i = 0; i < Deferred.Length; i++) Push(Deferred[i]);
                        Deferred.Clear();
                        if (Heap.Length > 0) continue;
                    }
                    if (P.AllowAdaptiveRelaxation && RelaxationStage < 2 && TriCount > TargetTriangles)
                    {
                        RelaxationStage++;
                        if (RelaxationStage == 1)
                        {
                            P.MinNormalDot = math.min(P.MinNormalDot, -0.15);
                            P.MinQuality = math.min(P.MinQuality, 1e-4);
                        }
                        else
                        {
                            P.MinNormalDot = math.min(P.MinNormalDot, -0.5);
                            P.MinQuality = 0.0;
                        }
                        Deferred.Clear();
                        LastRemainingWithDeferred = -1;
                        SeedInitialCandidates();
                        if (Heap.Length > 0) continue;
                    }
                    break;
                }
                if (budget.MaxPops <= 0) break;
                budget.MaxPops--;
                budget.PopsDone++;
                CollapseCandidate c = Pop();

                if (c.Weld == 1)
                {
                    if (!Alive(c.A) || !Alive(c.B) ||
                        Version[c.A] != c.VersionA || Version[c.B] != c.VersionB)
                    { Counters.HeapStalePops++; continue; }
                    if (Locked[c.A] == 1 && Locked[c.B] == 1) { Counters.RejectedLocked++; continue; }
                    if (math.distancesq(Position[c.A], Position[c.B]) > P.WeldTolSq * 4.0)
                    { Counters.RejectedInvalidPlacement++; continue; }
                    int weldReduction = CountSharedTriangles(c.A, c.B);
                    if (weldReduction > TriCount - TargetTriangles)
                    { Deferred.Add(c); Counters.DeferredOverRemaining++; continue; }
                    if (!ApplyMerge(c.A, c.B, Position[c.A], true, ref ScratchA, ref ScratchC,
                            trace, pairedCandidate: false))
                    { Counters.RejectedInvalidPlacement++; continue; }
                    budget.CollapseBudget--;
                    budget.CollapsesDone++;
                    Counters.VertexMerges++;
                    RecordAcceptedCost(c.Cost);
                    LastRemainingWithDeferred = -1;
                    continue;
                }

                if (!IsCurrent(c)) { Counters.HeapStalePops++; Counters.RejectedStale++; continue; }
                if (Locked[c.A] == 1 && Locked[c.B] == 1) { Counters.RejectedLocked++; continue; }

                int reduction = PrepareMerge(c.A, c.B, ref ScratchA);
                if (reduction < 0) { Counters.RejectedStale++; continue; }

                bool pairRequested = c.PartnerA >= 0;
                bool partnerValid = false;
                int partnerReduction = 0;
                int code = ValidateMerge(c.A, c.B, c.Position);
                if (!CollapsePlacementLockValid(c.A, c.B, c.Position))
                {
                    Counters.RejectedLocked++;
                    continue;
                }
                if (P.SeamSafeCollapse && !pairRequested)
                {
                    // Guard against any stale unpaired candidate moving a seam vertex or removing a seam vertex.
                    if (HasSeamTwins(c.B) ||
                        (HasSeamTwins(c.A) && math.distancesq(Position[c.A], c.Position) > 1e-24))
                    {
                        Counters.RejectedInvalidPlacement++;
                        continue;
                    }
                }
                if (code == RejectNone && pairRequested)
                {
                    bool partnerCurrent = Alive(c.PartnerA) && Alive(c.PartnerB) &&
                        Version[c.PartnerA] == c.PartnerVersionA &&
                        Version[c.PartnerB] == c.PartnerVersionB;
                    if (!partnerCurrent ||
                        (P.SeamSafeCollapse && (!AreSameSeamGroup(c.A, c.PartnerA) || !AreSameSeamGroup(c.B, c.PartnerB))))
                    {
                        Counters.RejectedStale++;
                        if (c.Retries < P.MaxRetries &&
                            MakeCandidate(c.A, c.B, c.Retries + 1, ref ScratchC, out CollapseCandidate retryStalePartner) &&
                            retryStalePartner.PartnerA >= 0)
                            Push(retryStalePartner);
                        continue;
                    }

                    if (!CollapsePlacementLockValid(c.PartnerA, c.PartnerB, c.Position))
                    {
                        Counters.RejectedLocked++;
                        if (c.Retries < P.MaxRetries &&
                            MakeCandidate(c.A, c.B, c.Retries + 1, ref ScratchC, out CollapseCandidate retryLockedPartner) &&
                            retryLockedPartner.PartnerA >= 0)
                            Push(retryLockedPartner);
                        continue;
                    }

                    partnerReduction = PrepareMerge(c.PartnerA, c.PartnerB, ref ScratchB);
                    partnerValid = partnerReduction >= 0 &&
                        HasValidLinkCondition(c.A, c.B, reduction) &&
                        HasValidLinkCondition(c.PartnerA, c.PartnerB, partnerReduction) &&
                        CollapsePairsAreIndependent(c.A, c.B, c.PartnerA, c.PartnerB);
                    if (!partnerValid)
                    {
                        Counters.RejectedInvalidPlacement++;
                        if (c.Retries < P.MaxRetries &&
                            MakeCandidate(c.A, c.B, c.Retries + 1, ref ScratchC, out CollapseCandidate retryInvalidPair) &&
                            retryInvalidPair.PartnerA >= 0)
                            Push(retryInvalidPair);
                        continue;
                    }
                    code = ValidateMerge(c.PartnerA, c.PartnerB, c.Position);
                }
                if (code != RejectNone)
                {
                    if (code == RejectFlip) Counters.RejectedFlip++;
                    else if (code == RejectNormalDot) Counters.RejectedNormalDot++;
                    else if (code == RejectUvFoldover) Counters.RejectedUvFoldover++;
                    else Counters.RejectedSliver++;
                    if (c.Retries < P.MaxRetries &&
                        MakeCandidate(c.A, c.B, c.Retries + 1, ref ScratchC, out CollapseCandidate retryInvalidPlacement) &&
                        (!pairRequested || retryInvalidPlacement.PartnerA >= 0))
                        Push(retryInvalidPlacement);
                    continue;
                }

                int total = reduction + partnerReduction;
                if (total > TriCount - TargetTriangles)
                {
                    // The cheapest remaining candidate overshoots the exact target: hold it
                    // aside and keep going; a boundary-edge or weld collapse may fit exactly.
                    Deferred.Add(c);
                    Counters.DeferredOverRemaining++;
                    continue;
                }

                if (partnerValid)
                {
                    // Every condition that can reject either side was checked above. The
                    // independent fans make both core commits infallible, so neither side can
                    // be left partially collapsed by a later validation failure.
                    if (P.SeamSafeCollapse)
                    {
                        double3 pk = Position[c.A];
                        double3 pr = Position[c.B];
                        double3 axis = pk - pr;
                        double axisLenSq = math.lengthsq(axis);
                        double sharedT = axisLenSq > 1e-24
                            ? math.clamp(math.dot(c.Position - pr, axis) / axisLenSq, 0.0, 1.0)
                            : 1.0;
                        ApplyMergeCoreWithT(c.A, c.B, c.Position, sharedT, false, trace, pairedCandidate: true);
                        ApplyMergeCoreWithT(c.PartnerA, c.PartnerB, c.Position, sharedT, false, trace, pairedCandidate: true);
                    }
                    else
                    {
                        ApplyMergeCore(c.A, c.B, c.Position, false, trace, pairedCandidate: true);
                        ApplyMergeCore(c.PartnerA, c.PartnerB, c.Position, false, trace, pairedCandidate: true);
                    }
                    budget.CollapseBudget -= 2;
                    budget.CollapsesDone += 2;
                    Counters.VertexMerges += 2;
                    RefreshCandidates(c.A, ref ScratchA, ref ScratchC);
                    if (!P.SeamSafeCollapse) ResumePaused(c.A, ref ScratchA, ref ScratchC, trace);
                    RefreshCandidates(c.PartnerA, ref ScratchB, ref ScratchD);
                    if (!P.SeamSafeCollapse) ResumePaused(c.PartnerA, ref ScratchB, ref ScratchD, trace);
                }
                else
                {
                    if (!ApplyMerge(c.A, c.B, c.Position, false, ref ScratchA, ref ScratchC,
                            trace, pairedCandidate: false))
                    { Counters.RejectedInvalidPlacement++; continue; }
                    budget.CollapseBudget--;
                    budget.CollapsesDone++;
                    Counters.VertexMerges++;
                }
                LastRemainingWithDeferred = -1;
                RecordAcceptedCost(c.Cost);
            }
            // A chunk that ended with the target still unreached, no collapse applied and
            // pops still available can never make further progress (heap/deferred exhausted).
            Stalled = budget.CollapsesDone == 0 && budget.MaxPops > 0 && TriCount > TargetTriangles ? 1 : 0;
        }

        private void RecordAcceptedCost(double cost)
        {
            if (!IsFiniteDouble(cost)) return;
            cost = math.max(0.0, cost);
            if (CollapseCosts.IsCreated) CollapseCosts.Add(cost);
            Counters.AcceptedCollapseCostCount++;
            Counters.AcceptedCollapseCostTotal += cost;
            if (cost > Counters.AcceptedCollapseCostMax) Counters.AcceptedCollapseCostMax = cost;
        }

        private bool CollapsePlacementLockValid(int a, int b, double3 p)
        {
            if (Locked[a] != 0 && Locked[b] != 0) return false;
            if (Locked[b] != 0) return false; // queued candidates always keep the locked endpoint
            return Locked[a] == 0 || math.distancesq(Position[a], p) <= 1e-24;
        }

        private bool CollapsePairsAreIndependent(int a, int b, int c, int d)
        {
            if (a == c || a == d || b == c || b == d) return false;
            return !FanTouchesPair(a, c, d) && !FanTouchesPair(b, c, d);
        }

        private bool FanTouchesPair(int vertex, int a, int b)
        {
            for (int node = Head[vertex]; node >= 0; node = Next[node])
            {
                int triangle = node / 3;
                if (TriActive[triangle] == 0) continue;
                int3 tri = Triangle[triangle];
                if (tri.x == a || tri.y == a || tri.z == a ||
                    tri.x == b || tri.y == b || tri.z == b) return true;
            }
            return false;
        }

        private static bool IsFiniteDouble(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    }

    /// <summary>
    /// Scalar state that must survive a job invocation: Unity copies the job struct into the
    /// scheduler, so only native container contents return to the caller. Everything Execute
    /// mutates outside of native arrays is snapshotted here and reloaded by the managed loop.
    /// </summary>
    internal struct ContextScalars
    {
        public int TriCount;
        public int ActiveVertexCount;
        public int NextSeq;
        public int SetupDone;
        public int LastRemainingWithDeferred;
        public int HeapCompactThreshold;
        public int Stalled;
        public int RelaxationStage;
        public double MinNormalDot;
        public double MinQuality;
        public int CollapseBudget;
        public int MaxPops;
        public int PopsDone;
        public int CollapsesDone;
        public ReductionCounters Counters;
    }

    /// <summary>
    /// One Burst job drives the entire collapse loop over the flat arrays in ReductionContext.
    /// The engine re-runs the job in chunks so cancellation and progress stay responsive.
    /// </summary>
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    internal struct ReductionJob : IJob
    {
        public ReductionContext Context;
        public NativeArray<ContextScalars> Scalars;

        public void Execute() => ReductionJobExecution.Run(ref Context, Scalars,
            default(DecimationCollapseTraceWriter));
    }

    /// <summary>Only scheduled when opt-in tracing is enabled; all NativeArray fields are valid.</summary>
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    internal struct ReductionTraceJob : IJob
    {
        public ReductionContext Context;
        public NativeArray<ContextScalars> Scalars;
        public NativeArray<DecimationCollapseTraceEvent> TraceEvents;
        public NativeArray<int> TraceState;

        public void Execute() => ReductionJobExecution.Run(ref Context, Scalars,
            new DecimationCollapseTraceWriter { Events = TraceEvents, State = TraceState });
    }

    internal static class ReductionJobExecution
    {
        internal static void Run(ref ReductionContext context, NativeArray<ContextScalars> scalars,
            DecimationCollapseTraceWriter trace)
        {
            ContextScalars s = scalars[0];
            var budget = new ReductionBudget
            {
                CollapseBudget = s.CollapseBudget,
                MaxPops = s.MaxPops,
                PopsDone = s.PopsDone,
                CollapsesDone = s.CollapsesDone
            };
            context.TriCount = s.TriCount;
            context.ActiveVertexCount = s.ActiveVertexCount;
            context.NextSeq = s.NextSeq;
            context.SetupDone = s.SetupDone != 0;
            context.LastRemainingWithDeferred = s.LastRemainingWithDeferred;
            context.HeapCompactThreshold = s.HeapCompactThreshold;
            context.Counters = s.Counters;
            context.ExecuteChunk(ref budget, trace);
            s.TriCount = context.TriCount;
            s.ActiveVertexCount = context.ActiveVertexCount;
            s.NextSeq = context.NextSeq;
            s.SetupDone = context.SetupDone ? 1 : 0;
            s.LastRemainingWithDeferred = context.LastRemainingWithDeferred;
            s.HeapCompactThreshold = context.HeapCompactThreshold;
            s.Stalled = context.Stalled;
            s.PopsDone = budget.PopsDone;
            s.CollapsesDone = budget.CollapsesDone;
            s.Counters = context.Counters;
            scalars[0] = s;
        }
    }
}
