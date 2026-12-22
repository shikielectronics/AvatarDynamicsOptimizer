using SHIKI.AvatarOptimization.Algorithms;
using SHIKI.AvatarOptimization.Safety.Animation;

namespace SHIKI.AvatarOptimization.Pipeline.Passes
{
    internal sealed class BlendShapeOptimizePass : IOptimizationPass
    {
        public string Name => "BlendShapeOptimize";
        public bool ShouldExecute(OptimizationContext context) => context.Config.optimizeBlendShapes;

        public void Execute(OptimizationContext context)
        {
            var plan = new BindingRemapPlan();
            var result = BlendShapeOptimizer.Optimize(context.WorkingRoot, context.ReferenceGraph,
                context.Config, context.Report, context.CloneRegistry, plan);
            if (result.Changed && plan.HasChanges)
                AnimationBindingRemapper.RemapWorkingAvatar(context.WorkingRoot, plan, context.CloneRegistry);
        }
    }

    internal sealed class SkinnedMeshMergePass : IOptimizationPass
    {
        public string Name => "SkinnedMeshMerge";
        public bool ShouldExecute(OptimizationContext context) =>
            context.Config.mergeSkinnedMeshes || context.Config.mergeStaticMeshesIntoSkinned;

        public void Execute(OptimizationContext context)
        {
            if (context.Config.mergeStaticMeshesIntoSkinned)
            {
                StaticToSkinnedMeshConverter.ConvertAll(context.WorkingRoot, context.Config,
                    context.ReferenceGraph, context.Report, context.CloneRegistry);
            }
            if (context.Config.mergeSkinnedMeshes)
            {
                var plan = new BindingRemapPlan();
                SkinnedMeshMerger.Merge(context.WorkingRoot, context.ReferenceGraph, context.Config,
                    context.Report, context.CloneRegistry, plan);
            }
        }
    }

    internal sealed class AnimatorOptimizePass : IOptimizationPass
    {
        public string Name => "AnimatorOptimize";
        public bool ShouldExecute(OptimizationContext context) => context.Config.optimizeAnimators;

        public void Execute(OptimizationContext context)
        {
            AnimatorControllerOptimizer.Optimize(context.WorkingRoot, context.Config,
                context.Report, context.CloneRegistry);
        }
    }

    internal sealed class PhysBoneOptimizePass : IOptimizationPass
    {
        public string Name => "PhysBoneOptimize";
        public bool ShouldExecute(OptimizationContext context) => context.Config.optimizePhysBones;

        public void Execute(OptimizationContext context)
        {
            if (context.PhysicsUnreadable)
            {
                PhysicsRetention.ReportScanSkipped(context.Report, null);
                return;
            }
            var result = PhysBoneOptimizer.OptimizeInternal(context.WorkingRoot, context.ReferenceGraph,
                context.Config, context.Report, false);
            context.ExplainedPhysBoneIds.UnionWith(result.RemovedPhysBoneIds);
            foreach (var replacement in result.PhysBoneReplacements)
                context.PhysBoneReplacements[replacement.Key] = replacement.Value;
            foreach (var replacement in result.ColliderReplacements)
                context.ColliderReplacements[replacement.Key] = replacement.Value;
        }
    }
}
