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
        public bool ShouldExecute(OptimizationContext context) => context.Config.mergeSkinnedMeshes;

        public void Execute(OptimizationContext context)
        {
            var plan = new BindingRemapPlan();
            SkinnedMeshMerger.Merge(context.WorkingRoot, context.ReferenceGraph, context.Config,
                context.Report, context.CloneRegistry, plan);
        }
    }

    internal sealed class PhysBoneOptimizePass : IOptimizationPass
    {
        public string Name => "PhysBoneOptimize";
        public bool ShouldExecute(OptimizationContext context) => context.Config.optimizePhysBones;

        public void Execute(OptimizationContext context)
        {
            PhysBoneOptimizer.Optimize(context.WorkingRoot, context.ReferenceGraph, context.Config, context.Report);
        }
    }
}
