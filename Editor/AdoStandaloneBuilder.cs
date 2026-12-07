using System;
using System.IO;
using System.Threading;
using SHIKI.ADO;
using SHIKI.AvatarOptimization;
using SHIKI.AvatarOptimization.Pipeline;
using SHIKI.AvatarOptimization.Pipeline.Passes;
using UnityEditor;
using UnityEngine;

namespace SHIKI.ADO.Editor
{
    public static class AdoStandaloneBuilder
    {
        public static OptimizationReport BuildCopy(GameObject sourceAvatar, AdoProfileData profile,
            out GameObject optimizedCopy, out string prefabPath, CancellationToken cancellationToken = default)
        {
            if (!sourceAvatar) throw new ArgumentNullException(nameof(sourceAvatar));
            var config = AdoRunner.ToCoreConfig(profile);
            var report = CoreOptimizationRunner.RunCopy(sourceAvatar, config, null, out optimizedCopy, out prefabPath, cancellationToken);
            if (optimizedCopy)
            {
                AdoRunner.StripAdoComponents(optimizedCopy);
                var marker = optimizedCopy.AddComponent<AdoAppliedMarker>();
                marker.appliedAtIso = DateTimeOffset.Now.ToString("O");
                marker.executionSource = "Standalone";
                PrefabUtility.SaveAsPrefabAsset(optimizedCopy, prefabPath);
                string reportPath = Path.GetDirectoryName(prefabPath)?.Replace('\\', '/') + "/ado_report.json";
                File.WriteAllText(reportPath, JsonUtility.ToJson(report, true));
                AssetDatabase.ImportAsset(reportPath, ImportAssetOptions.ForceSynchronousImport);
            }
            return report;
        }

        public static StagedCopyOperation BeginBuildCopy(GameObject sourceAvatar, AdoProfileData profile,
            CancellationToken cancellationToken = default)
        {
            if (!sourceAvatar) throw new ArgumentNullException(nameof(sourceAvatar));
            var config = AdoRunner.ToCoreConfig(profile);
            var transaction = OptimizationTransaction.BeginCopy(sourceAvatar, config.outputFolder, "_Optimized");
            try
            {
                var operation = new StagedCopyOperation(transaction, config, cancellationToken);
                transaction = null;
                return operation;
            }
            finally
            {
                transaction?.Dispose();
            }
        }

        public sealed class StagedCopyOperation : IDisposable
        {
            private enum Phase
            {
                Optimizing,
                Saving,
                Completed,
                Canceled,
                Faulted
            }

            private readonly CancellationToken cancellationToken;
            private readonly OptimizationReport report;
            private readonly OptimizationPipelineMetrics metrics;
            private OptimizationTransaction transaction;
            private StagedOptimizationRun run;
            private Phase phase = Phase.Optimizing;
            private int saveStep;
            private bool cancelRequested;
            private bool disposeRequested;
            private bool disposed;

            internal StagedCopyOperation(OptimizationTransaction transaction, OptimizationConfig config,
                CancellationToken cancellationToken)
            {
                this.transaction = transaction;
                this.cancellationToken = cancellationToken;
                PrefabPath = transaction.OutputFolder + "/Avatar.prefab";
                run = OptimizationPipeline.BeginStaged(transaction.WorkingRoot, config,
                    DefaultOptimizationPasses.Create(config), cancellationToken);
                report = run.Report;
                metrics = run.Metrics;
            }

            public string PrefabPath { get; }
            public GameObject OptimizedCopy { get; private set; }
            public OptimizationReport Report => report;
            public OptimizationPipelineMetrics Metrics => metrics;
            public Exception Error { get; private set; }
            public string CurrentPass => run?.CurrentPass;
            public bool IsCompleted => phase == Phase.Completed;
            public bool IsCanceled => phase == Phase.Canceled;
            public bool IsFaulted => phase == Phase.Faulted;
            public bool IsFinished => IsCompleted || IsCanceled || IsFaulted;

            public float Progress
            {
                get
                {
                    if (IsFinished) return 1f;
                    if (phase == Phase.Saving) return 0.98f;
                    return run != null ? Mathf.Clamp01(run.Progress * 0.95f) : 0f;
                }
            }

            public void Cancel()
            {
                if (disposed || IsFinished) return;
                cancelRequested = true;
                run?.Cancel();
            }

            public bool Poll()
            {
                if (disposed) return IsFinished;
                if (IsFinished) return FinishDisposal();
                try
                {
                    if (phase == Phase.Optimizing)
                    {
                        if (cancelRequested || cancellationToken.IsCancellationRequested) run?.Cancel();
                        bool finished = run != null && run.Poll();
                        if (run != null && run.IsFaulted)
                        {
                            TransitionToFaulted(run.Error ?? new InvalidOperationException("The optimization pipeline failed."));
                            return FinishDisposal();
                        }
                        if (run != null && run.IsCanceled)
                        {
                            TransitionToCanceled();
                            return FinishDisposal();
                        }
                        bool cancelNow = cancelRequested || cancellationToken.IsCancellationRequested;
                        if (cancelNow && (run == null || run.IsFinished))
                        {
                            TransitionToCanceled();
                            return FinishDisposal();
                        }
                        if (!finished) return false;
                        phase = Phase.Saving;
                        saveStep = 0;
                        return false;
                    }

                    if (phase == Phase.Saving) return FinishDisposal(PollSaving());
                    return FinishDisposal();
                }
                catch (OperationCanceledException)
                {
                    TransitionToCanceled();
                    return FinishDisposal();
                }
                catch (Exception exception)
                {
                    TransitionToFaulted(exception);
                    return FinishDisposal();
                }
            }

            private bool FinishDisposal(bool finished = true)
            {
                if (disposeRequested && IsFinished)
                {
                    disposed = true;
                    Cleanup();
                }
                return finished;
            }

            private bool PollSaving()
            {
                if (cancelRequested || cancellationToken.IsCancellationRequested)
                {
                    TransitionToCanceled();
                    return true;
                }

                switch (saveStep)
                {
                    case 0:
                    {
                        var working = transaction != null ? transaction.WorkingRoot : null;
                        if (!working) throw new InvalidOperationException("The optimized copy is missing.");
                        AdoRunner.StripAdoComponents(working);
                        var marker = working.AddComponent<AdoAppliedMarker>();
                        marker.appliedAtIso = DateTimeOffset.Now.ToString("O");
                        marker.executionSource = "Standalone";
                        saveStep = 1;
                        return false;
                    }
                    case 1:
                    {
                        var working = transaction != null ? transaction.WorkingRoot : null;
                        if (!working) throw new InvalidOperationException("The optimized copy is missing.");
                        PrefabUtility.SaveAsPrefabAsset(working, PrefabPath);
                        saveStep = 2;
                        return false;
                    }
                    case 2:
                    {
                        File.WriteAllText(ReportPath, JsonUtility.ToJson(Report, true));
                        saveStep = 3;
                        return false;
                    }
                    case 3:
                    {
                        AssetDatabase.ImportAsset(ReportPath, ImportAssetOptions.ForceSynchronousImport);
                        transaction?.Commit();
                        OptimizedCopy = transaction != null ? transaction.WorkingRoot : null;
                        phase = Phase.Completed;
                        return true;
                    }
                    default:
                        phase = Phase.Completed;
                        return true;
                }
            }

            private string ReportPath =>
                Path.GetDirectoryName(PrefabPath)?.Replace('\\', '/') + "/ado_report.json";

            private void TransitionToCanceled()
            {
                OptimizedCopy = null;
                phase = Phase.Canceled;
                Cleanup();
            }

            private void TransitionToFaulted(Exception exception)
            {
                Error = exception;
                OptimizedCopy = null;
                phase = Phase.Faulted;
                Cleanup();
            }

            private void Cleanup()
            {
                if (run != null)
                {
                    run.Cancel();
                    run.Dispose();
                    run = null;
                }
                transaction?.Dispose();
                transaction = null;
            }

            public void Dispose()
            {
                if (disposed) return;
                if (!IsFinished)
                {
                    disposeRequested = true;
                    Cancel();
                    for (int i = 0; i < 2 && !IsFinished; i++)
                    {
                        if (run != null && run.HasRunningStep) break;
                        Poll();
                    }
                    if (!IsFinished) return;
                }
                disposed = true;
                Cleanup();
            }
        }
    }
}
