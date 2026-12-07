using System;
using System.Collections.Generic;
using System.Threading;
using SHIKI.AvatarOptimization.Pipeline.Passes;
using SHIKI.AvatarOptimization.Safety;
using UnityEditor;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Pipeline
{
    /// <summary>
    /// Entry point for running the shared optimization pipeline (Standalone copy or In-Place build copy).
    /// </summary>
    public static class CoreOptimizationRunner
    {
        public static OptimizationReport RunInPlace(GameObject workingRoot, OptimizationConfig config,
            IEnumerable<IOptimizationPass> passes = null, CancellationToken cancellationToken = default)
        {
            return RunInPlace(workingRoot, config, passes, cancellationToken, out _);
        }

        public static OptimizationReport RunInPlace(GameObject workingRoot, OptimizationConfig config,
            IEnumerable<IOptimizationPass> passes, CancellationToken cancellationToken,
            out OptimizationPipelineMetrics metrics)
        {
            if (!workingRoot) throw new ArgumentNullException(nameof(workingRoot));
            if (config == null) throw new ArgumentNullException(nameof(config));

            using var tx = OptimizationTransaction.BeginInPlace(workingRoot);
            var activePasses = passes ?? DefaultOptimizationPasses.Create(config);
            var report = OptimizationPipeline.Run(workingRoot, config, activePasses, cancellationToken, out metrics);
            tx.Commit();
            return report;
        }

        public static OptimizationReport RunCopy(GameObject sourceAvatar, OptimizationConfig config,
            IEnumerable<IOptimizationPass> passes, out GameObject optimizedCopy, out string prefabPath,
            CancellationToken cancellationToken = default)
        {
            if (!sourceAvatar) throw new ArgumentNullException(nameof(sourceAvatar));
            if (config == null) throw new ArgumentNullException(nameof(config));

            using var tx = OptimizationTransaction.BeginCopy(sourceAvatar, config.outputFolder, "_Optimized");
            var activePasses = passes ?? DefaultOptimizationPasses.Create(config);
            var report = OptimizationPipeline.Run(tx.WorkingRoot, config, activePasses, cancellationToken);
            prefabPath = tx.OutputFolder + "/Avatar.prefab";
            PrefabUtility.SaveAsPrefabAsset(tx.WorkingRoot, prefabPath);
            optimizedCopy = tx.WorkingRoot;
            tx.Commit();
            return report;
        }
    }
}
