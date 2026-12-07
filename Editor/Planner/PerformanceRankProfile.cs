using System;
using System.Collections.Generic;
using System.IO;
using SHIKI.AvatarOptimization;
using UnityEngine;

namespace SHIKI.ADO.Editor
{
    public enum AdoPerformancePlatform
    {
        VRChatPC = 0,
        VRChatAndroid = 1,
        Cluster = 2,
        Custom = 3
    }

    public enum AdoPerformanceRank
    {
        Excellent = 0,
        Good = 1,
        Medium = 2,
        Poor = 3
    }

    public enum AdoMetricKind
    {
        Triangles = 0,
        SkinnedMeshes = 1,
        MaterialSlots = 2,
        Bones = 3,
        PhysBones = 4,
        AffectedTransforms = 5,
        TextureMemoryMB = 6
    }

    public readonly struct AdoMetricStatus
    {
        public readonly AdoMetricKind Kind;
        public readonly float Current;
        public readonly float Limit;

        public AdoMetricStatus(AdoMetricKind kind, float current, float limit)
        {
            Kind = kind;
            Current = current;
            Limit = limit;
        }

        public bool Exceeds => Current > Limit + 1e-4f;
        public float Excess => Math.Max(0f, Current - Limit);
    }

    [Serializable]
    public sealed class PerformanceRankBudget
    {
        public string label = "";
        public long triangles;
        public int skinnedMeshes;
        public int materialSlots;
        public int bones;
        public int physBones;
        public int affectedTransforms;
        public int textureMemoryMB;

        public PerformanceRankBudget() { }

        public PerformanceRankBudget(string label, long triangles, int skinnedMeshes, int materialSlots,
            int bones, int physBones, int affectedTransforms, int textureMemoryMB)
        {
            this.label = label ?? "";
            this.triangles = triangles;
            this.skinnedMeshes = skinnedMeshes;
            this.materialSlots = materialSlots;
            this.bones = bones;
            this.physBones = physBones;
            this.affectedTransforms = affectedTransforms;
            this.textureMemoryMB = textureMemoryMB;
        }

        public List<AdoMetricStatus> Evaluate(AvatarMetricsSnapshot metrics)
        {
            var result = new List<AdoMetricStatus>(7);
            if (metrics == null) return result;
            float textureMb = metrics.textureBytesEstimate / (1024f * 1024f);
            result.Add(new AdoMetricStatus(AdoMetricKind.Triangles, metrics.triangles, triangles));
            result.Add(new AdoMetricStatus(AdoMetricKind.SkinnedMeshes, metrics.skinnedMeshRenderers, skinnedMeshes));
            result.Add(new AdoMetricStatus(AdoMetricKind.MaterialSlots, metrics.materialSlots, materialSlots));
            result.Add(new AdoMetricStatus(AdoMetricKind.Bones, metrics.bones, bones));
            result.Add(new AdoMetricStatus(AdoMetricKind.PhysBones, metrics.physBones, physBones));
            result.Add(new AdoMetricStatus(AdoMetricKind.AffectedTransforms, metrics.affectedTransforms, affectedTransforms));
            result.Add(new AdoMetricStatus(AdoMetricKind.TextureMemoryMB, textureMb, textureMemoryMB));
            return result;
        }

        public bool Meets(AvatarMetricsSnapshot metrics)
        {
            foreach (var status in Evaluate(metrics))
                if (status.Exceeds) return false;
            return true;
        }

        public PerformanceRankBudget Clone()
        {
            return new PerformanceRankBudget(label, triangles, skinnedMeshes, materialSlots, bones,
                physBones, affectedTransforms, textureMemoryMB);
        }
    }

    /// <summary>
    /// Data-driven VRChat PC / Android performance-rank limits plus Cluster VRM and Custom
    /// budgets. The profile is JSON round-trippable so users can update limits without a code
    /// change. ADO-only: this type is never referenced from AvatarTransmute UI.
    /// </summary>
    [Serializable]
    public sealed class PerformanceRankProfile
    {
        public List<PerformanceRankBudget> pcRanks = new List<PerformanceRankBudget>();
        public List<PerformanceRankBudget> androidRanks = new List<PerformanceRankBudget>();
        public PerformanceRankBudget clusterVrm0 = new PerformanceRankBudget(
            "Cluster VRM0", 80000, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue);
        public PerformanceRankBudget clusterVrm1 = new PerformanceRankBudget(
            "Cluster VRM1", 72000, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue);
        public PerformanceRankBudget custom = new PerformanceRankBudget(
            "Custom", 70000, 2, 8, 150, 8, 64, 75);

        public static PerformanceRankProfile CreateDefault()
        {
            var profile = new PerformanceRankProfile();
            profile.pcRanks.Clear();
            profile.pcRanks.Add(new PerformanceRankBudget("PC Excellent", 32000, 1, 4, 75, 4, 16, 40));
            profile.pcRanks.Add(new PerformanceRankBudget("PC Good", 70000, 2, 8, 150, 8, 64, 75));
            profile.pcRanks.Add(new PerformanceRankBudget("PC Medium", 70000, 8, 16, 256, 16, 128, 110));
            profile.pcRanks.Add(new PerformanceRankBudget("PC Poor", 70000, 16, 32, 400, 32, 256, 150));

            profile.androidRanks.Clear();
            profile.androidRanks.Add(new PerformanceRankBudget("Android Excellent", 7500, 1, 1, 75, 0, 0, 10));
            profile.androidRanks.Add(new PerformanceRankBudget("Android Good", 10000, 1, 2, 75, 4, 16, 25));
            profile.androidRanks.Add(new PerformanceRankBudget("Android Medium", 15000, 2, 4, 110, 8, 32, 40));
            profile.androidRanks.Add(new PerformanceRankBudget("Android Poor", 20000, 4, 8, 130, 8, 64, 75));
            return profile;
        }

        public PerformanceRankBudget GetBudget(AdoPerformancePlatform platform, AdoPerformanceRank rank,
            bool clusterVrm1 = false)
        {
            int index = Mathf.Clamp((int)rank, 0, 3);
            switch (platform)
            {
                case AdoPerformancePlatform.VRChatPC:
                    EnsureDefaults();
                    return pcRanks[index];
                case AdoPerformancePlatform.VRChatAndroid:
                    EnsureDefaults();
                    return androidRanks[index];
                case AdoPerformancePlatform.Cluster:
                    return clusterVrm1 ? clusterVrm1Budget : clusterVrm0;
                default:
                    return custom;
            }
        }

        public PerformanceRankBudget GetBudget(int platform, int rank, bool clusterVrm1 = false) =>
            GetBudget((AdoPerformancePlatform)Mathf.Clamp(platform, 0, 3),
                (AdoPerformanceRank)Mathf.Clamp(rank, 0, 3), clusterVrm1);

        private PerformanceRankBudget clusterVrm1Budget => clusterVrm1;

        private void EnsureDefaults()
        {
            if (pcRanks == null || pcRanks.Count < 4)
            {
                var defaults = CreateDefault();
                pcRanks = defaults.pcRanks;
            }
            if (androidRanks == null || androidRanks.Count < 4)
            {
                var defaults = CreateDefault();
                androidRanks = defaults.androidRanks;
            }
        }

        public string ToJson(bool prettyPrint = true) => JsonUtility.ToJson(this, prettyPrint);

        public static PerformanceRankProfile FromJson(string json, bool fallbackToDefault = true)
        {
            if (!string.IsNullOrEmpty(json))
            {
                try
                {
                    var profile = JsonUtility.FromJson<PerformanceRankProfile>(json);
                    if (profile != null)
                    {
                        profile.EnsureDefaults();
                        if (profile.custom == null) profile.custom = new PerformanceRankBudget();
                        if (profile.clusterVrm0 == null)
                            profile.clusterVrm0 = new PerformanceRankBudget("Cluster VRM0", 80000,
                                int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue);
                        if (profile.clusterVrm1 == null)
                            profile.clusterVrm1 = new PerformanceRankBudget("Cluster VRM1", 72000,
                                int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue);
                        return profile;
                    }
                }
                catch (Exception)
                {
                    if (!fallbackToDefault) throw;
                }
            }
            return fallbackToDefault ? CreateDefault() : null;
        }

        public void SaveToJson(string path)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("A path is required.", nameof(path));
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(path, ToJson(true), new System.Text.UTF8Encoding(false));
        }

        public static PerformanceRankProfile LoadFromJson(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return CreateDefault();
            return FromJson(File.ReadAllText(path));
        }
    }
}
