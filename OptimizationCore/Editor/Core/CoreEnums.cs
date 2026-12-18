namespace SHIKI.AvatarOptimization
{
    public enum OcclusionRole
    {
        Auto = 0,
        Inner = 1,
        Cover = 2,
        Exclude = 3
    }

    public enum MeshProtection
    {
        Auto = 0,
        Keep = 1,
        Reduce = 2
    }

    public enum BoneMergeMode
    {
        Keep = 0,
        Auto = 1,
        Reduce = 2,
        SelectedToParent = 3
    }

    public enum PhysBoneMergeMode
    {
        LegacySingleGroup = 0,
        AllCompatibleGroups = 1
    }

    public enum MaterialMergePolicy
    {
        Auto = 0,
        Never = 1,
        GroupWith = 2
    }

    public enum OptimizationSeverity
    {
        Info = 0,
        Warning = 1,
        Error = 2
    }

    public enum ReferenceConfidence
    {
        Exact = 0,
        Conservative = 1,
        Unknown = 2
    }

    public enum ProtectionScope
    {
        GameObjectActive = 0,
        RendererEnabled = 1,
        MeshGeometry = 2,
        BlendShape = 3,
        Material = 4,
        BoneTransform = 5,
        PhysBone = 6
    }
}
