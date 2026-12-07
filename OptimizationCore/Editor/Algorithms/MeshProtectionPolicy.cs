namespace SHIKI.AvatarOptimization
{
    /// <summary>全体設定とRenderer個別設定から形状削減の保護方針を解決する。</summary>
    internal static class MeshProtectionPolicy
    {
        internal static MeshProtection Resolve(OptimizationConfig options, MeshOptimizationRule rule)
        {
            if (rule != null && rule.useCustomProtection) return rule.protection;
            return options != null ? options.defaultMeshProtection : MeshProtection.Auto;
        }

        internal static bool ShouldKeepWholeMesh(OptimizationConfig options, MeshOptimizationRule rule) =>
            Resolve(options, rule) == MeshProtection.Keep;
    }
}
