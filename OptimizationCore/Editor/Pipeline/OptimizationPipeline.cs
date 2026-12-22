using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using SHIKI.AvatarOptimization.Safety;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Pipeline
{
    public sealed class OptimizationContext
    {
        public GameObject WorkingRoot { get; }
        public OptimizationConfig Config { get; }
        public OptimizationReport Report { get; }
        public AvatarReferenceGraph ReferenceGraph { get; }
        public AssetCloneRegistry CloneRegistry { get; }
        public CancellationToken CancellationToken { get; }
        internal readonly HashSet<int> ExplainedPhysBoneIds = new HashSet<int>();
        internal readonly Dictionary<int, int> ColliderReplacements = new Dictionary<int, int>();
        internal readonly Dictionary<int, int> PhysBoneReplacements = new Dictionary<int, int>();
        internal readonly HashSet<int> RemovedTransformIds = new HashSet<int>();
        internal PhysicsRetentionSnapshot PhysicsSnapshot;
        internal bool PhysicsUnreadable;

        public OptimizationContext(GameObject workingRoot, OptimizationConfig config,
            OptimizationReport report, AvatarReferenceGraph referenceGraph,
            AssetCloneRegistry cloneRegistry, CancellationToken cancellationToken)
        {
            WorkingRoot = workingRoot;
            Config = config;
            Report = report;
            ReferenceGraph = referenceGraph;
            CloneRegistry = cloneRegistry;
            CancellationToken = cancellationToken;
        }
    }

    public interface IOptimizationPass
    {
        string Name { get; }
        bool ShouldExecute(OptimizationContext context);
        void Execute(OptimizationContext context);
    }

    public interface IOptimizationPassStep : IDisposable
    {
        bool IsComplete { get; }
        float Progress { get; }
        bool Poll();
    }

    public interface IStagedOptimizationPass : IOptimizationPass
    {
        IOptimizationPassStep BeginStaged(OptimizationContext context);
    }

    public interface IBlockingOptimizationPassStep
    {
    }

    [Serializable]
    public sealed class OptimizationPipelineMetrics
    {
        public int executedPasses;
        public int fullAnalyzeCalls;
        public int passMetricMeasurements;
        public double beforeAnalyzeMs;
        public double referenceGraphMs;
        public double physicsSnapshotMs;
        public double physicsVerifyMs;
        public double passMetricsMs;
        public double afterAnalyzeMs;
        public double totalMs;
        public List<string> blockingPasses = new List<string>();
    }

    public static class OptimizationPipeline
    {
        public static OptimizationReport Run(GameObject workingRoot, OptimizationConfig config,
            IEnumerable<IOptimizationPass> passes, CancellationToken cancellationToken = default)
        {
            return Run(workingRoot, config, passes, cancellationToken, out _);
        }

        public static OptimizationReport Run(GameObject workingRoot, OptimizationConfig config,
            IEnumerable<IOptimizationPass> passes, CancellationToken cancellationToken,
            out OptimizationPipelineMetrics metrics)
        {
            if (!workingRoot) throw new ArgumentNullException(nameof(workingRoot));
            if (config == null) throw new ArgumentNullException(nameof(config));

            metrics = new OptimizationPipelineMetrics();
            var total = Stopwatch.StartNew();
            var report = new OptimizationReport { avatarName = workingRoot.name };

            var sw = Stopwatch.StartNew();
            report.before = CoreAvatarAnalyzer.Analyze(workingRoot, report);
            sw.Stop();
            metrics.beforeAnalyzeMs = sw.Elapsed.TotalMilliseconds;
            metrics.fullAnalyzeCalls++;
            if (report.HasErrors)
                throw new InvalidOperationException("Missing Scriptを修復してから実行してください。");

            sw.Restart();
            var graph = AvatarReferenceGraph.Build(workingRoot, config.conservativeReferenceProtection);
            sw.Stop();
            metrics.referenceGraphMs = sw.Elapsed.TotalMilliseconds;

            var clones = new AssetCloneRegistry();
            var context = new OptimizationContext(workingRoot, config, report, graph, clones, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            sw.Restart();
            context.PhysicsSnapshot = PhysicsRetention.CaptureSnapshot(workingRoot, graph, config, report,
                cancellationToken);
            context.PhysicsUnreadable = context.PhysicsSnapshot != null && context.PhysicsSnapshot.Unreadable;
            sw.Stop();
            metrics.physicsSnapshotMs = sw.Elapsed.TotalMilliseconds;

            var current = new RenderMetricsSnapshot(report.before.triangles, report.before.bones);
            if (passes != null)
            {
                foreach (var pass in passes)
                {
                    if (pass == null) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!pass.ShouldExecute(context)) continue;

                    var beforePass = current;
                    sw.Restart();
                    pass.Execute(context);
                    sw.Stop();
                    var durationMs = sw.Elapsed.TotalMilliseconds;

                    sw.Restart();
                    var afterPass = CoreAvatarAnalyzer.MeasureRenderMetrics(workingRoot);
                    sw.Stop();
                    metrics.passMetricsMs += sw.Elapsed.TotalMilliseconds;
                    metrics.passMetricMeasurements++;
                    metrics.executedPasses++;
                    current = afterPass;

                    report.passes.Add(new PassExecutionRecord
                    {
                        passName = pass.Name,
                        executed = true,
                        durationMs = durationMs,
                        trianglesDelta = afterPass.Triangles - beforePass.Triangles,
                        bonesDelta = afterPass.Bones - beforePass.Bones
                    });
                }
            }

            sw.Restart();
            report.after = CoreAvatarAnalyzer.Analyze(workingRoot, report);
            sw.Stop();
            metrics.afterAnalyzeMs = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            PhysicsRetention.VerifySnapshot(workingRoot, report, context.PhysicsSnapshot,
                context.ExplainedPhysBoneIds, context.ColliderReplacements,
                context.PhysBoneReplacements, context.RemovedTransformIds);
            sw.Stop();
            metrics.physicsVerifyMs = sw.Elapsed.TotalMilliseconds;
            metrics.fullAnalyzeCalls++;
            total.Stop();
            metrics.totalMs = total.Elapsed.TotalMilliseconds;
            return report;
        }

        public static StagedOptimizationRun BeginStaged(GameObject workingRoot, OptimizationConfig config,
            IEnumerable<IOptimizationPass> passes, CancellationToken cancellationToken = default)
        {
            if (!workingRoot) throw new ArgumentNullException(nameof(workingRoot));
            if (config == null) throw new ArgumentNullException(nameof(config));
            return new StagedOptimizationRun(workingRoot, config, passes, cancellationToken);
        }

        public static IOptimizationPassStep CreateStep(IOptimizationPass pass, OptimizationContext context)
        {
            if (pass == null) throw new ArgumentNullException(nameof(pass));
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (pass is IStagedOptimizationPass stagedPass) return stagedPass.BeginStaged(context);
            return new SynchronousOptimizationPassStep(pass, context);
        }

        private sealed class SynchronousOptimizationPassStep : IOptimizationPassStep, IBlockingOptimizationPassStep
        {
            private readonly IOptimizationPass pass;
            private readonly OptimizationContext context;
            private bool complete;

            internal SynchronousOptimizationPassStep(IOptimizationPass pass, OptimizationContext context)
            {
                this.pass = pass;
                this.context = context;
            }

            public bool IsComplete => complete;
            public float Progress => complete ? 1f : 0f;

            public bool Poll()
            {
                if (complete) return true;
                try
                {
                    pass.Execute(context);
                    return true;
                }
                finally
                {
                    complete = true;
                }
            }

            public void Dispose()
            {
                complete = true;
            }
        }
    }

    public sealed class StagedOptimizationRun : IDisposable
    {
        private enum RunStage
        {
            BeforeScan,
            ReferenceGraph,
            PassBegin,
            PassStep,
            AfterScan,
            Completed,
            Canceled,
            Faulted
        }

        private readonly GameObject workingRoot;
        private readonly OptimizationConfig config;
        private readonly List<IOptimizationPass> passes = new List<IOptimizationPass>();
        private readonly CancellationTokenSource linkedCancellation;
        private readonly CancellationToken cancellationToken;
        private readonly Stopwatch stageWatch = new Stopwatch();
        private readonly OptimizationPipelineMetrics metrics = new OptimizationPipelineMetrics();
        private readonly OptimizationReport report;
        private CoreAvatarAnalyzer.MetricsScan beforeScan;
        private CoreAvatarAnalyzer.MetricsScan afterScan;
        private AvatarReferenceGraph referenceGraph;
        private AssetCloneRegistry cloneRegistry;
        private OptimizationContext context;
        private IOptimizationPassStep activeStep;
        private RenderMetricsSnapshot current;
        private RunStage stage = RunStage.BeforeScan;
        private int passCursor;
        private double passComputeMs;
        private double passTotalMs;
        private bool disposed;

        internal StagedOptimizationRun(GameObject workingRoot, OptimizationConfig config,
            IEnumerable<IOptimizationPass> passes, CancellationToken cancellationToken)
        {
            this.workingRoot = workingRoot;
            this.config = config;
            if (passes != null)
            {
                foreach (var pass in passes)
                    if (pass != null) this.passes.Add(pass);
            }
            report = new OptimizationReport { avatarName = workingRoot.name };
            linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            this.cancellationToken = linkedCancellation.Token;
        }

        public OptimizationReport Report => report;
        public OptimizationPipelineMetrics Metrics => metrics;
        public AssetCloneRegistry CloneRegistry => cloneRegistry;
        public Exception Error { get; private set; }
        public string CurrentPass { get; private set; }
        public bool IsCompleted => stage == RunStage.Completed;
        public bool IsCanceled => stage == RunStage.Canceled;
        public bool IsFaulted => stage == RunStage.Faulted;
        public bool IsFinished => IsCompleted || IsCanceled || IsFaulted;
        public bool HasRunningStep => activeStep != null && !activeStep.IsComplete;

        public float Progress
        {
            get
            {
                if (IsFinished) return 1f;
                switch (stage)
                {
                    case RunStage.BeforeScan:
                        return 0.02f;
                    case RunStage.ReferenceGraph:
                        return 0.12f;
                    case RunStage.PassBegin:
                    case RunStage.PassStep:
                        float count = Math.Max(1, passes.Count);
                        float passSpan = 0.76f;
                        float completed = Math.Min(Math.Max(0, passCursor - 1), passes.Count);
                        float stepProgress = activeStep != null ? Mathf.Clamp01(activeStep.Progress) : 0f;
                        return Mathf.Clamp01(0.14f + passSpan * (completed + stepProgress) / count);
                    case RunStage.AfterScan:
                        return 0.94f;
                    default:
                        return 1f;
                }
            }
        }

        public void Cancel()
        {
            if (disposed || IsFinished) return;
            linkedCancellation.Cancel();
        }

        public bool Poll()
        {
            if (disposed) return true;
            if (IsFinished) return true;
            try
            {
                switch (stage)
                {
                    case RunStage.BeforeScan:
                        PollBeforeScan();
                        break;
                    case RunStage.ReferenceGraph:
                        PollReferenceGraph();
                        break;
                    case RunStage.PassBegin:
                        BeginNextPass();
                        break;
                    case RunStage.PassStep:
                        PollPass();
                        break;
                    case RunStage.AfterScan:
                        PollAfterScan();
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                ReleaseFinishedStep();
                EnterCanceled();
            }
            catch (Exception exception)
            {
                ReleaseFinishedStep();
                Error = exception;
                EnterFaulted();
            }
            return IsFinished;
        }

        private void PollBeforeScan()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (beforeScan == null) beforeScan = CoreAvatarAnalyzer.CreateScan(workingRoot, report);
            stageWatch.Restart();
            bool finished = beforeScan.Step(8, 16, 64);
            stageWatch.Stop();
            metrics.beforeAnalyzeMs += stageWatch.Elapsed.TotalMilliseconds;
            if (!finished) return;

            report.before = beforeScan.Snapshot;
            metrics.fullAnalyzeCalls++;
            beforeScan = null;
            if (report.HasErrors)
                throw new InvalidOperationException("Missing Scriptを修復してから実行してください。");
            stage = RunStage.ReferenceGraph;
        }

        private void PollReferenceGraph()
        {
            cancellationToken.ThrowIfCancellationRequested();
            stageWatch.Restart();
            referenceGraph = AvatarReferenceGraph.Build(workingRoot, config.conservativeReferenceProtection);
            stageWatch.Stop();
            metrics.referenceGraphMs = stageWatch.Elapsed.TotalMilliseconds;

            cloneRegistry = new AssetCloneRegistry();
            context = new OptimizationContext(workingRoot, config, report, referenceGraph, cloneRegistry,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            stageWatch.Restart();
            context.PhysicsSnapshot = PhysicsRetention.CaptureSnapshot(workingRoot, referenceGraph, config, report,
                cancellationToken);
            context.PhysicsUnreadable = context.PhysicsSnapshot != null && context.PhysicsSnapshot.Unreadable;
            stageWatch.Stop();
            metrics.physicsSnapshotMs = stageWatch.Elapsed.TotalMilliseconds;
            cancellationToken.ThrowIfCancellationRequested();
            current = new RenderMetricsSnapshot(report.before.triangles, report.before.bones);
            stage = RunStage.PassBegin;
        }

        private void BeginNextPass()
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (passCursor < passes.Count)
            {
                var pass = passes[passCursor++];
                if (!pass.ShouldExecute(context)) continue;

                CurrentPass = pass.Name;
                passComputeMs = 0d;
                stageWatch.Restart();
                activeStep = OptimizationPipeline.CreateStep(pass, context);
                stageWatch.Stop();
                passComputeMs += stageWatch.Elapsed.TotalMilliseconds;
                if (activeStep is IBlockingOptimizationPassStep || !(pass is IStagedOptimizationPass))
                    metrics.blockingPasses.Add(pass.Name);
                stage = RunStage.PassStep;
                return;
            }

            CurrentPass = null;
            stage = RunStage.AfterScan;
        }

        private void PollPass()
        {
            if (cancellationToken.IsCancellationRequested && activeStep is IBlockingOptimizationPassStep)
                cancellationToken.ThrowIfCancellationRequested();
            stageWatch.Restart();
            bool finished;
            try
            {
                finished = activeStep.Poll();
            }
            finally
            {
                stageWatch.Stop();
                passComputeMs += stageWatch.Elapsed.TotalMilliseconds;
            }
            if (!finished) return;

            var step = activeStep;
            activeStep = null;
            step.Dispose();
            cancellationToken.ThrowIfCancellationRequested();

            var beforePass = current;
            stageWatch.Restart();
            var afterPass = CoreAvatarAnalyzer.MeasureRenderMetrics(workingRoot);
            stageWatch.Stop();
            metrics.passMetricsMs += stageWatch.Elapsed.TotalMilliseconds;
            metrics.passMetricMeasurements++;
            metrics.executedPasses++;
            current = afterPass;
            passTotalMs += passComputeMs;

            report.passes.Add(new PassExecutionRecord
            {
                passName = CurrentPass,
                executed = true,
                durationMs = passComputeMs,
                trianglesDelta = afterPass.Triangles - beforePass.Triangles,
                bonesDelta = afterPass.Bones - beforePass.Bones
            });
            CurrentPass = null;
            stage = RunStage.PassBegin;
        }

        private void PollAfterScan()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (afterScan == null) afterScan = CoreAvatarAnalyzer.CreateScan(workingRoot, report);
            stageWatch.Restart();
            bool finished = afterScan.Step(8, 16, 64);
            stageWatch.Stop();
            metrics.afterAnalyzeMs += stageWatch.Elapsed.TotalMilliseconds;
            if (!finished) return;

            report.after = afterScan.Snapshot;
            stageWatch.Restart();
            PhysicsRetention.VerifySnapshot(workingRoot, report,
                context != null ? context.PhysicsSnapshot : null,
                context != null ? context.ExplainedPhysBoneIds : null,
                context != null ? context.ColliderReplacements : null,
                context != null ? context.PhysBoneReplacements : null,
                context != null ? context.RemovedTransformIds : null);
            stageWatch.Stop();
            metrics.physicsVerifyMs += stageWatch.Elapsed.TotalMilliseconds;
            metrics.fullAnalyzeCalls++;
            afterScan = null;
            metrics.totalMs = metrics.beforeAnalyzeMs + metrics.referenceGraphMs + metrics.physicsSnapshotMs +
                              passTotalMs + metrics.passMetricsMs + metrics.afterAnalyzeMs + metrics.physicsVerifyMs;
            stage = RunStage.Completed;
        }

        private void ReleaseFinishedStep()
        {
            if (activeStep == null) return;
            if (!activeStep.IsComplete && !(activeStep is IBlockingOptimizationPassStep)) return;
            activeStep.Dispose();
            activeStep = null;
        }

        private void EnterCanceled()
        {
            beforeScan?.Cancel();
            beforeScan = null;
            afterScan?.Cancel();
            afterScan = null;
            CurrentPass = null;
            stage = RunStage.Canceled;
        }

        private void EnterFaulted()
        {
            beforeScan?.Cancel();
            beforeScan = null;
            afterScan?.Cancel();
            afterScan = null;
            CurrentPass = null;
            stage = RunStage.Faulted;
        }

        public void Dispose()
        {
            if (disposed) return;
            if (!IsFinished)
            {
                linkedCancellation.Cancel();
                if (activeStep == null || activeStep.IsComplete ||
                    activeStep is IBlockingOptimizationPassStep) Poll();
            }
            beforeScan?.Cancel();
            beforeScan = null;
            afterScan?.Cancel();
            afterScan = null;
            if (activeStep != null && activeStep.IsComplete)
            {
                activeStep.Dispose();
                activeStep = null;
            }
            if (activeStep != null && !activeStep.IsComplete) return;
            linkedCancellation.Dispose();
            disposed = true;
        }
    }
}
