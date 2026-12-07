using nadena.dev.ndmf;
using SHIKI.ADO.Bridge.Ndmf;
using SHIKI.ADO.Editor;
using UnityEditor;

[assembly: ExportsPlugin(typeof(AdoNdmfPlugin))]

namespace SHIKI.ADO.Bridge.Ndmf
{
    [InitializeOnLoad]
    public sealed class AdoNdmfPlugin : Plugin<AdoNdmfPlugin>
    {
        static AdoNdmfPlugin()
        {
            AdoExecutionGuard.RegisterNdmfAvailability(true);
        }

        public override string DisplayName => "Avatar Dynamics Optimizer";

        protected override void Configure()
        {
            InPhase(BuildPhase.Optimizing)
                .Run("Avatar Dynamics Optimizer", ctx =>
                {
                    if (!ctx.AvatarRootObject) return;
                    var component = AdoRunner.FindOptimizerComponent(ctx.AvatarRootObject);
                    if (!component || !component.enabledOptimization || !component.applyOnNdmfBuild)
                    {
                        AdoRunner.StripAdoComponents(ctx.AvatarRootObject);
                        return;
                    }
                    if (!AdoExecutionGuard.HasExecuted(ctx.AvatarRootObject))
                        AdoRunner.RunInPlace(ctx.AvatarRootObject, component.profile, AdoExecutionSource.Ndmf);
                });
        }
    }
}
