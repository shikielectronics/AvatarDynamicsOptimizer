using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Decimation
{
    /// <summary>
    /// Frame-staged form of <see cref="DecimationEngine.DecimateBatch"/>. The same production
    /// Burst jobs, mesh readers and output builders are used, but mesh capture, job waves and
    /// output construction are split across caller-driven <see cref="Poll"/> calls so the editor
    /// remains interactive and cancellation can be observed between waves.
    /// </summary>
    public static partial class DecimationEngine
    {
        public static StagedBatchOperation BeginStagedBatch(IReadOnlyList<DecimationBatchRequest> requests,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return new StagedBatchOperation(requests, cancellationToken);
        }

        /// <summary>
        /// Owns the native reduction contexts and the generated output meshes of a staged batch.
        /// Only <see cref="Poll"/> may advance it; call it from the Unity main thread.
        /// </summary>
        public sealed class StagedBatchOperation : IDisposable
        {
            private enum Phase
            {
                Reading,
                Running,
                Building,
                Canceling,
                Faulting,
                Completed,
                Canceled,
                Faulted
            }

            private enum BuildStage
            {
                None,
                NormalsTangents,
                Mesh,
                BlendShapes,
                Finish
            }

            private const int MaxBlendShapeFramesPerPoll = 4;

            private readonly DecimationBatchRequest[] requests;
            private readonly ReductionContext[] contexts;
            private readonly MeshReadData[] reads;
            private readonly NativeArray<ContextScalars>[] scalars;
            private readonly int[] sourceTriangles;
            private readonly int[] targets;
            private readonly bool[] reducedFlags;
            private readonly bool[] activeFlags;
            private readonly Mesh[] outputs;
            private readonly DecimationResult[] results;
            private readonly List<JobHandle> handles = new List<JobHandle>();
            private readonly List<int> activeIndices = new List<int>();
            private readonly CancellationTokenSource linkedCancellation;
            private readonly CancellationToken cancellationToken;

            private Phase phase;
            private int readIndex;
            private int buildIndex;
            private int completedCount;
            private int activeCount;
            private bool completed;
            private bool disposed;
            private bool outputsTransferred;
            private Exception error;
            private BuildStage buildStage;
            private OutputGeometry buildGeometry;
            private bool buildReduced;
            private int buildFrame;
            private int buildFrameCount;
            private bool readStarted;
            private int readBlendFrame;
            private int readBlendFrameCount;
            private Vector3[] readBlendVertices;
            private Vector3[] readBlendNormals;
            private Vector3[] readBlendTangents;

            internal StagedBatchOperation(IReadOnlyList<DecimationBatchRequest> requests,
                CancellationToken cancellationToken)
            {
                if (requests == null) throw new ArgumentNullException(nameof(requests));
                int count = requests.Count;
                this.requests = new DecimationBatchRequest[count];
                for (int i = 0; i < count; i++) this.requests[i] = requests[i];
                contexts = new ReductionContext[count];
                reads = new MeshReadData[count];
                scalars = new NativeArray<ContextScalars>[count];
                sourceTriangles = new int[count];
                targets = new int[count];
                reducedFlags = new bool[count];
                activeFlags = new bool[count];
                outputs = new Mesh[count];
                results = new DecimationResult[count];
                linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                this.cancellationToken = linkedCancellation.Token;
                phase = count == 0 ? Phase.Completed : Phase.Reading;
                completed = count == 0;
            }

            public int TotalMeshes => requests.Length;
            public int CompletedMeshes => phase == Phase.Completed ? requests.Length : completedCount;
            public bool IsCompleted => completed;
            public bool IsCanceled => phase == Phase.Canceled;
            public bool IsFaulted => phase == Phase.Faulted;
            public Exception Error => error;
            public bool IsDisposed => disposed;

            public float Progress
            {
                get
                {
                    int count = requests.Length;
                    if (count == 0) return 1f;
                    if (completed) return 1f;
                    switch (phase)
                    {
                        case Phase.Reading:
                            return 0.15f * readIndex / count;
                        case Phase.Running:
                            return 0.15f + 0.6f * completedCount / count;
                        case Phase.Building:
                            return 0.75f + 0.25f * buildIndex / count;
                        default:
                            return 1f;
                    }
                }
            }

            /// <summary>Advances the operation by a bounded amount. Returns true once it is finished.</summary>
            public bool Poll()
            {
                if (disposed) return true;
                if (completed) return true;
                try
                {
                    switch (phase)
                    {
                        case Phase.Reading:
                            ReadNext();
                            break;
                        case Phase.Running:
                            RunNextWave();
                            break;
                        case Phase.Building:
                            BuildNextOutput();
                            break;
                        case Phase.Canceling:
                            TryFinishCancellation();
                            break;
                        case Phase.Faulting:
                            TryFinishFault();
                            break;
                    }
                }
                catch (OperationCanceledException)
                {
                    BeginCancellation();
                }
                catch (Exception exception)
                {
                    Fail(exception);
                }
                return completed;
            }

            /// <summary>
            /// Advances several light stages within an editor-update budget. Unlike <see cref="Poll"/>,
            /// it never waits for a running job wave: it returns as soon as scheduled work is pending.
            /// </summary>
            public bool PollBudgeted()
            {
                if (disposed) return true;
                if (completed) return true;
                long started = Stopwatch.GetTimestamp();
                long budget = Math.Max(1L, Stopwatch.Frequency / 250L);
                do
                {
                    for (int i = 0; i < handles.Count; i++)
                        if (!handles[i].IsCompleted) return false;
                    if (Poll()) return true;
                    if (handles.Count > 0) return false;
                }
                while (Stopwatch.GetTimestamp() - started < budget);
                return completed;
            }

            /// <summary>
            /// Returns ownership of the generated meshes to the caller. Valid once after a
            /// successful completion. The operation no longer destroys them on Dispose.
            /// </summary>
            public DecimationResult[] TakeResults()
            {
                if (disposed) throw new ObjectDisposedException(nameof(StagedBatchOperation));
                if (phase != Phase.Completed)
                    throw new InvalidOperationException("The staged decimation batch has not completed successfully.");
                if (outputsTransferred)
                    throw new InvalidOperationException("The staged decimation results have already been transferred.");
                outputsTransferred = true;
                return results;
            }

            public void Cancel()
            {
                if (disposed || completed || phase == Phase.Faulting || phase == Phase.Faulted) return;
                linkedCancellation.Cancel();
                BeginCancellation();
            }

            private void BeginCancellation()
            {
                if (completed) return;
                phase = Phase.Canceling;
                if (handles.Count == 0) FinishCancellation();
            }

            private void TryFinishCancellation()
            {
                for (int i = 0; i < handles.Count; i++)
                    if (!handles[i].IsCompleted) return;
                FinishCancellation();
            }

            private void FinishCancellation()
            {
                CompleteHandles();
                ReleaseNative();
                DestroyUntransferredOutputs();
                phase = Phase.Canceled;
                completed = true;
            }

            private void Fail(Exception exception)
            {
                error = exception;
                if (handles.Count > 0)
                {
                    phase = Phase.Faulting;
                    JobHandle.ScheduleBatchedJobs();
                    return;
                }
                phase = Phase.Faulted;
                ReleaseNative();
                DestroyUntransferredOutputs();
                completed = true;
            }

            private void TryFinishFault()
            {
                for (int i = 0; i < handles.Count; i++)
                    if (!handles[i].IsCompleted) return;
                CompleteHandles();
                ReleaseNative();
                DestroyUntransferredOutputs();
                phase = Phase.Faulted;
                completed = true;
            }

            private void ReadNext()
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!readStarted)
                {
                    int index = readIndex;
                    var req = requests[index];
                    if (!req.Source) throw new ArgumentNullException(nameof(req.Source));
                    if (req.TargetTriangleCount < 0) throw new ArgumentOutOfRangeException(nameof(req.TargetTriangleCount));
                    if (!req.Source.isReadable)
                        throw new InvalidOperationException("The source mesh must have Read/Write enabled.");
                    var options = req.Options ?? new DecimationOptions();
                    DecimationValidation.Validate(options, req.Source.vertexCount);

                    int vertexCount = req.Source.vertexCount;
                    int triangleCount = CountTriangles(req.Source);
                    int target = Math.Min(req.TargetTriangleCount, triangleCount);
                    sourceTriangles[index] = triangleCount;
                    targets[index] = target;
                    reads[index] = new MeshReadData();
                    readBlendFrame = 0;
                    readBlendFrameCount = 0;

                    if (triangleCount > 0 && vertexCount > 0)
                    {
                        ReadInto(req.Source, req.SkinnedRenderer, options, ref contexts[index], cancellationToken,
                            triangleCount, vertexCount, target, reads[index], Allocator.Persistent, true);
                        reducedFlags[index] = true;
                        readBlendFrameCount = contexts[index].BlendShapeFrameCount;
                        if (readBlendFrameCount > 0)
                        {
                            readBlendVertices = new Vector3[vertexCount];
                            readBlendNormals = new Vector3[vertexCount];
                            readBlendTangents = new Vector3[vertexCount];
                        }
                    }

                    readStarted = true;
                    if (readBlendFrameCount > 0) return;
                }

                if (readBlendFrame < readBlendFrameCount)
                {
                    ProcessBlendShapeRead();
                    if (readBlendFrame < readBlendFrameCount) return;
                }

                FinishRead();
            }

            private void ProcessBlendShapeRead()
            {
                var req = requests[readIndex];
                int vertexCount = req.Source.vertexCount;
                double invDiagonal = 1.0 / reads[readIndex].Diagonal;
                long started = Stopwatch.GetTimestamp();
                long budget = Math.Max(1L, Stopwatch.Frequency / 500L);
                int processed = 0;
                while (readBlendFrame < readBlendFrameCount &&
                       processed < MaxBlendShapeFramesPerPoll)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ReadBlendShapeFrame(req.Source, vertexCount, invDiagonal, ref contexts[readIndex],
                        reads[readIndex], readBlendFrame,
                        readBlendVertices, readBlendNormals, readBlendTangents);
                    readBlendFrame++;
                    processed++;
                    if (Stopwatch.GetTimestamp() - started >= budget) break;
                }
            }

            private void FinishRead()
            {
                int index = readIndex;
                int vertexCount = requests[index].Source.vertexCount;
                if (reducedFlags[index] &&
                    targets[index] < sourceTriangles[index] && vertexCount > 1)
                {
                    var container = new NativeArray<ContextScalars>(1, Allocator.Persistent);
                    container[0] = new ContextScalars
                    {
                        TriCount = contexts[index].TriCount,
                        ActiveVertexCount = contexts[index].ActiveVertexCount,
                        NextSeq = contexts[index].NextSeq,
                        SetupDone = contexts[index].SetupDone ? 1 : 0,
                        LastRemainingWithDeferred = contexts[index].LastRemainingWithDeferred,
                        HeapCompactThreshold = contexts[index].HeapCompactThreshold,
                        Stalled = 0,
                        RelaxationStage = 0,
                        MinNormalDot = contexts[index].P.MinNormalDot,
                        MinQuality = contexts[index].P.MinQuality,
                        Counters = contexts[index].Counters
                    };
                    scalars[index] = container;
                    activeFlags[index] = true;
                    activeCount++;
                }

                ReleaseBlendShapeScratch();
                readStarted = false;
                readBlendFrame = 0;
                readBlendFrameCount = 0;
                readIndex++;
                if (readIndex >= requests.Length) phase = Phase.Running;
            }

            private void ReleaseBlendShapeScratch()
            {
                readBlendVertices = null;
                readBlendNormals = null;
                readBlendTangents = null;
            }

            private void RunNextWave()
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (handles.Count == 0)
                {
                    if (completedCount >= activeCount)
                    {
                        phase = Phase.Building;
                        return;
                    }

                    for (int i = 0; i < requests.Length; i++)
                    {
                        if (!activeFlags[i]) continue;
                        ContextScalars state = scalars[i][0];
                        state.CollapseBudget = ChunkCollapses;
                        state.MaxPops = ChunkCollapses * 12 + 4096;
                        state.PopsDone = 0;
                        state.CollapsesDone = 0;
                        scalars[i][0] = state;
                        var job = new ReductionJob { Context = contexts[i], Scalars = scalars[i] };
                        handles.Add(job.Schedule());
                        activeIndices.Add(i);
                    }
                    if (handles.Count > 0) JobHandle.ScheduleBatchedJobs();
                    return;
                }

                for (int i = 0; i < handles.Count; i++)
                    if (!handles[i].IsCompleted) return;

                for (int i = 0; i < handles.Count; i++) handles[i].Complete();

                for (int k = 0; k < activeIndices.Count; k++)
                {
                    int index = activeIndices[k];
                    ContextScalars state = scalars[index][0];
                    contexts[index].TriCount = state.TriCount;
                    contexts[index].ActiveVertexCount = state.ActiveVertexCount;
                    contexts[index].NextSeq = state.NextSeq;
                    contexts[index].SetupDone = state.SetupDone != 0;
                    contexts[index].LastRemainingWithDeferred = state.LastRemainingWithDeferred;
                    contexts[index].HeapCompactThreshold = state.HeapCompactThreshold;
                    contexts[index].Counters = state.Counters;
                    if (contexts[index].TriCount <= targets[index] || state.Stalled != 0)
                    {
                        activeFlags[index] = false;
                        completedCount++;
                    }
                }
                handles.Clear();
                activeIndices.Clear();
                if (completedCount >= activeCount)
                    phase = Phase.Building;
            }

            private void BuildNextOutput()
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (buildIndex >= requests.Length)
                {
                    phase = Phase.Completed;
                    completed = true;
                    return;
                }

                var req = requests[buildIndex];
                switch (buildStage)
                {
                    case BuildStage.None:
                        buildReduced = reducedFlags[buildIndex];
                        if (!buildReduced)
                        {
                            outputs[buildIndex] = BuildCopy(req.Source, req.Source.vertexCount);
                            buildStage = BuildStage.Finish;
                            return;
                        }
                        buildGeometry = BuildOutputGeometry(req.Source, ref contexts[buildIndex],
                            req.Source.vertexCount, reads[buildIndex]);
                        buildStage = reads[buildIndex].HasNormalsSource && reads[buildIndex].HasTangentsSource
                            ? BuildStage.Mesh
                            : BuildStage.NormalsTangents;
                        return;
                    case BuildStage.NormalsTangents:
                        CompleteOutputGeometry(buildGeometry, reads[buildIndex]);
                        buildStage = BuildStage.Mesh;
                        return;
                    case BuildStage.Mesh:
                        Mesh output = CreateOutputMesh(req.Source, buildGeometry);
                        outputs[buildIndex] = output;
                        WriteBoneWeights(output, buildGeometry.Remap, ref contexts[buildIndex]);
                        output.bindposes = req.Source.bindposes;
                        buildFrame = 0;
                        buildFrameCount = GetBlendShapeFrameCount(ref contexts[buildIndex], reads[buildIndex]);
                        buildStage = buildFrameCount > 0 ? BuildStage.BlendShapes : BuildStage.Finish;
                        return;
                    case BuildStage.BlendShapes:
                        long started = Stopwatch.GetTimestamp();
                        long budget = Math.Max(1L, Stopwatch.Frequency / 500L);
                        int processed = 0;
                        while (buildFrame < buildFrameCount &&
                               processed < MaxBlendShapeFramesPerPoll)
                        {
                            WriteBlendShapeFrame(outputs[buildIndex], buildGeometry.Remap,
                                ref contexts[buildIndex], reads[buildIndex], reads[buildIndex].Diagonal,
                                buildFrame);
                            buildFrame++;
                            processed++;
                            if (Stopwatch.GetTimestamp() - started >= budget) break;
                        }
                        if (buildFrame >= buildFrameCount) buildStage = BuildStage.Finish;
                        return;
                    case BuildStage.Finish:
                        FinishBuild(req);
                        return;
                }
            }

            private void FinishBuild(DecimationBatchRequest req)
            {
                int index = buildIndex;
                int vertexCount = req.Source.vertexCount;
                int sourceTriangleCount = sourceTriangles[index];
                int target = targets[index];
                bool reduced = buildReduced;

                outputs[index].bounds = req.Source.bounds;
                var diagnostics = new DecimationDiagnostics();
                if (reduced)
                {
                    diagnostics.CopyFrom(contexts[index].Counters);
                    diagnostics.InitialVertices = vertexCount;
                    diagnostics.InitialTriangles = sourceTriangleCount;
                    diagnostics.FinalVertices = contexts[index].ActiveVertexCount;
                    diagnostics.FinalTriangles = contexts[index].TriCount;
                    diagnostics.HeapEntriesPeak = contexts[index].Counters.HeapEntriesPeak;
                    CopyAcceptedCollapseCostStats(ref contexts[index], diagnostics);
                }
                else
                {
                    diagnostics.InitialVertices = vertexCount;
                    diagnostics.InitialTriangles = sourceTriangleCount;
                    diagnostics.FinalVertices = vertexCount;
                    diagnostics.FinalTriangles = sourceTriangleCount;
                }

                int achieved = reduced ? contexts[index].TriCount : sourceTriangleCount;
                int collapses = reduced ? contexts[index].Counters.VertexMerges : 0;
                int flips = reduced ? contexts[index].Counters.RejectedFlip + contexts[index].Counters.RejectedNormalDot : 0;
                int slivers = reduced ? contexts[index].Counters.RejectedSliver : 0;
                results[index] = new DecimationResult(outputs[index], sourceTriangleCount, target, achieved,
                    collapses, flips, slivers, diagnostics);

                ReleaseContext(index);
                buildGeometry = null;
                buildStage = BuildStage.None;
                buildFrame = 0;
                buildFrameCount = 0;
                buildIndex++;
                if (buildIndex >= requests.Length)
                {
                    phase = Phase.Completed;
                    completed = true;
                }
            }

            private void CompleteHandles()
            {
                if (handles.Count == 0) return;
                JobHandle.ScheduleBatchedJobs();
                Exception completionError = null;
                for (int i = 0; i < handles.Count; i++)
                {
                    try
                    {
                        handles[i].Complete();
                    }
                    catch (Exception exception)
                    {
                        if (completionError == null) completionError = exception;
                    }
                }
                handles.Clear();
                activeIndices.Clear();
                if (completionError != null) throw completionError;
            }

            private void ReleaseContext(int index)
            {
                if (scalars[index].IsCreated) scalars[index].Dispose();
                scalars[index] = default(NativeArray<ContextScalars>);
                contexts[index].Dispose();
            }

            private void ReleaseNative()
            {
                ReleaseBlendShapeScratch();
                for (int i = 0; i < requests.Length; i++)
                {
                    if (scalars[i].IsCreated) scalars[i].Dispose();
                    scalars[i] = default(NativeArray<ContextScalars>);
                    contexts[i].Dispose();
                }
            }

            private void DestroyUntransferredOutputs()
            {
                if (outputsTransferred) return;
                for (int i = 0; i < outputs.Length; i++)
                {
                    if (!outputs[i]) continue;
                    UnityEngine.Object.DestroyImmediate(outputs[i]);
                    outputs[i] = null;
                }
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                linkedCancellation.Cancel();
                try
                {
                    CompleteHandles();
                }
                catch (Exception exception)
                {
                    if (error == null) error = exception;
                }
                finally
                {
                    ReleaseNative();
                    DestroyUntransferredOutputs();
                    linkedCancellation.Dispose();
                }
            }
        }
    }
}
